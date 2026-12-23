using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Web.Services;

public sealed record JointTrialReadRequest(
    Station Station,
    PlcConnection? Connection,
    IReadOnlyList<TagDefinition> Tags,
    Recipe? Recipe,
    string DataFilePath,
    DataFileFormat FileFormat);

public sealed record JointTrialReadRow(
    int TagId,
    string Name,
    string Address,
    TagDataSource Source,
    double? RawValue,
    double? EngineeringValue,
    string Display,
    string Unit,
    DataQuality Quality,
    string? QualityReason,
    LimitStatus Status,
    string StatusMessage,
    double ElapsedMs,
    bool ReadFailed,
    bool ConditionSkipped,
    string? ConditionNote);

/// <summary>
/// 多点联合试读：一次点击同时读取多个关联点位（PLC/文件顺序只读，不并发占闸门），
/// 随后按依赖顺序计算计算点位、评估条件采集，并统一给出精度格式化、限值判定与数据质量标记。
/// </summary>
public static class JointTrialReadService
{
    public static async Task<IReadOnlyList<JointTrialReadRow>> ReadAsync(
        ITagTrialReader reader,
        JointTrialReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(request);
        var tags = request.Tags.ToList();
        var baseTags = tags.Where(t => t.Source != TagDataSource.Computed).ToList();
        var baseResults = new Dictionary<int, TagTrialResult>();

        foreach (var tag in baseTags)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probeTag = tag.Clone();
            probeTag.Enabled = true;
            try
            {
                baseResults[tag.Id] = await reader.ReadAsync(
                    new TagTrialRequest(probeTag, request.Station, request.Connection, request.Recipe,
                        request.DataFilePath, request.FileFormat),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                baseResults[tag.Id] = TagTrialResult.Failed(DateTime.Now, 0, probeTag, $"试读异常：{ex.Message}");
            }
        }

        var variables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            if (tag.Source == TagDataSource.Computed)
            {
                continue;
            }

            variables[tag.Name.Trim()] = baseResults.TryGetValue(tag.Id, out var result)
                && result.Ok && result.Quality == DataQuality.Normal && result.EngineeringValue is { } value
                && double.IsFinite(value)
                    ? value
                    : null;
        }

        var computedResults = tags.Any(t => t.Source == TagDataSource.Computed)
            ? CalculatedTagGraph.EvaluateAll(tags, variables)
            : new Dictionary<int, ComputedTagValue>();

        // 计算后的工程值补进条件变量表，条件采集可以引用计算点位。
        foreach (var tag in tags.Where(t => t.Source == TagDataSource.Computed))
        {
            variables[tag.Name.Trim()] = computedResults.TryGetValue(tag.Id, out var computed)
                && computed.Ok && computed.Value is { } value && double.IsFinite(value)
                    ? value
                    : null;
        }

        var rows = new List<JointTrialReadRow>();
        foreach (var tag in tags)
        {
            if (tag.Source == TagDataSource.Computed)
            {
                var computed = computedResults.TryGetValue(tag.Id, out var evaluated)
                    ? evaluated
                    : new ComputedTagValue(false, null, "未参与计算（可能依赖循环或已停用）");
                var decoded = TrialTagDecoder.DecodeComputed(tag, computed, request.Recipe);
                var quality = decoded.Quality;
                var reason = decoded.QualityReason;
                var condition = EvaluateCondition(tag, variables);
                if (condition.Error is not null)
                {
                    quality = DataQuality.Invalid;
                    reason = condition.Error;
                }

                rows.Add(new JointTrialReadRow(
                    tag.Id,
                    tag.Name,
                    "计算表达式",
                    tag.Source,
                    decoded.RawNumeric,
                    decoded.EngineeringValue,
                    decoded.Display,
                    tag.Unit ?? "",
                    quality,
                    reason,
                    decoded.Status,
                    condition.Note ?? decoded.StatusMessage,
                    0,
                    decoded.ReadFailed,
                    condition.Skipped,
                    condition.Note));
                continue;
            }

            if (!baseResults.TryGetValue(tag.Id, out var result))
            {
                rows.Add(new JointTrialReadRow(
                    tag.Id, tag.Name, tag.Address, tag.Source, null, null, "—", tag.Unit ?? "",
                    DataQuality.Invalid, "未执行试读", LimitStatus.None, "未执行试读", 0, true, false, null));
                continue;
            }

            var quality2 = result.Quality;
            var reason2 = result.QualityReason;
            if (!result.Ok && quality2 == DataQuality.Normal)
            {
                quality2 = result.Error?.Contains("超时", StringComparison.Ordinal) == true
                    ? DataQuality.Timeout
                    : DataQuality.Invalid;
                reason2 = result.Error;
            }

            var display = !result.Ok
                ? "—"
                : quality2 != DataQuality.Normal
                    ? $"数据无效（{reason2 ?? "无效数据"}）"
                    : TagSampleTransform.FormatDisplay(
                        tag,
                        tag.DataType == PlcDataType.String ? result.Text : null,
                        result.EngineeringValue);
            var condition2 = EvaluateCondition(tag, variables);
            if (condition2.Error is not null)
            {
                quality2 = DataQuality.Invalid;
                reason2 = condition2.Error;
            }

            rows.Add(new JointTrialReadRow(
                tag.Id,
                tag.Name,
                tag.Source == TagDataSource.JsonFile ? tag.Address : result.Address,
                tag.Source,
                result.RawNumeric,
                result.EngineeringValue,
                display,
                tag.Unit ?? "",
                quality2,
                reason2,
                result.Status,
                condition2.Note ?? result.StatusMessage,
                result.ElapsedMs,
                !result.Ok,
                condition2.Skipped,
                condition2.Note));
        }

        return rows;
    }

    private static (bool Skipped, string? Note, string? Error) EvaluateCondition(
        TagDefinition tag,
        IReadOnlyDictionary<string, double?> variables)
    {
        if (string.IsNullOrWhiteSpace(tag.ConditionExpression))
        {
            return (false, null, null);
        }

        if (!TagExpressionEngine.TryEvaluateCondition(tag.ConditionExpression, variables, out var satisfied, out var error))
        {
            return (false, error, error);
        }

        return satisfied
            ? (false, "条件满足，将记录", null)
            : (true, "条件不满足，本次不记录", null);
    }
}
