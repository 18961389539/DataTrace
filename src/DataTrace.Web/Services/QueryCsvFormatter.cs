using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Export;
using DataTrace.Globalization;

namespace DataTrace.Web.Services;

/// <summary>
/// 查询记录导出的列与行格式：单次「导出 CSV」与按月分包后台导出共用同一份实现，
/// 两处各写一份时列顺序、宽表点位列与耗时空值口径很容易漂移。
/// </summary>
public static class QueryCsvFormatter
{
    private static readonly string[] BaseHeaders =
        ["触发时间", "流水号", "托盘码", "工站", "型号", "判定", "结果码", "结果说明", "耗时(ms)"];

    public static bool HasWorkOrderBinding(IEnumerable<CollectRecordListItem> items)
        => items.Any(item => item.Record.HasWorkOrderBinding);

    public static IReadOnlyList<string> CollectTagColumns(IEnumerable<CollectRecordListItem> items)
        => items
            .SelectMany(item => item.Record.TagValues ?? Array.Empty<TagValue>())
            .Select(TagColumnName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

    public static IReadOnlyList<string> BuildHeaders(bool wide, bool includeWorkOrder, IReadOnlyList<string> tagColumns)
    {
        var headers = new List<string>(BaseHeaders);
        if (includeWorkOrder)
        {
            headers.Add("工单");
            headers.Add("工单绑定时间");
        }

        if (wide)
        {
            headers.AddRange(tagColumns);
        }

        headers.Add("查询上下文");
        return headers;
    }

    public static IReadOnlyList<string?> BuildRow(
        CollectRecordListItem item,
        bool wide,
        bool includeWorkOrder,
        IReadOnlyList<string> tagColumns,
        string context)
    {
        var record = item.Record;
        var row = new List<string?>(BaseHeaders.Length + tagColumns.Count + 3)
        {
            record.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss"),
            record.SerialNo ?? "",
            record.PalletCode ?? "",
            record.StationCode ?? "",
            RecipeLabel(record.RecipeCode),
            DisplayLabels.JudgementTextLong(record.Judgement),
            record.ResultCode.ToString(),
            ResultCodes.Describe(record.ResultCode),
            DurationMsText(record.DurationMs)
        };
        if (includeWorkOrder)
        {
            row.Add(record.WorkOrderCodeSnapshot ?? "");
            row.Add(record.WorkOrderBoundAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "");
        }

        if (wide)
        {
            var map = (record.TagValues ?? Array.Empty<TagValue>())
                .GroupBy(TagColumnName, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => FormatTagExportValue(g.First()), StringComparer.Ordinal);
            foreach (var column in tagColumns)
            {
                row.Add(map.TryGetValue(column, out var value) ? value : "");
            }
        }

        row.Add(context);
        return row;
    }

    /// <summary>导出里的耗时给毫秒整数而不是表格里的 "412 ms"；无耗时留空避免被 Excel 当成 0 计入均值。</summary>
    public static string DurationMsText(int? durationMs)
        => durationMs is > 0 ? durationMs.Value.ToString() : "";

    public static string RecipeLabel(string? code)
        => string.IsNullOrEmpty(code) ? "未选型号" : code;

    public static string TagColumnName(TagValue tag)
        => tag.PositionIndex <= 0 ? tag.TagName : $"{tag.TagName}#{tag.PositionIndex}";

    public static string FormatTagExportValue(TagValue tag)
    {
        // 状态码映射点位导出显示名（如"尺寸不合格"），原始码值仍保留在明细页的原值列。
        if (tag.VerdictSnapshot is not null && !string.IsNullOrWhiteSpace(tag.TextValue))
        {
            return tag.TextValue;
        }

        if (tag.NumericValue is { } number)
        {
            return CsvExporter.Number(number);
        }

        return tag.TextValue ?? "";
    }
}
