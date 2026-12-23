using System.Text;
using DataTrace.Application.Runtime;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 待人工确认的数据缺口清单：从五类积压与无法证明设备事件留痕汇总，
/// 保留流水、托盘、设备事件号、事件身份、快照哈希、原因与人工核对要求，可导出 CSV。
/// </summary>
public sealed class DataGapReportService : IDataGapReportService
{
    private readonly ICollectionBacklogService _backlog;
    private readonly DataRootPaths _paths;
    private readonly IUnprovenDeviceEventStore? _unproven;

    public DataGapReportService(
        ICollectionBacklogService backlog,
        DataRootPaths paths,
        IUnprovenDeviceEventStore? unproven = null)
    {
        _backlog = backlog;
        _paths = paths;
        _unproven = unproven;
    }

    public async Task<DataGapReport> BuildAsync(CancellationToken cancellationToken = default)
    {
        var overview = await _backlog.BuildAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<UnprovenDeviceEvent> unproven = [];
        if (_unproven is not null)
        {
            try
            {
                unproven = await _unproven.ListAsync(includeResolved: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var items = new List<DataGapItem>();
        var matchedUnproven = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in overview.Items)
        {
            if (!NeedsManualConfirmation(item))
            {
                continue;
            }

            var matched = MatchUnproven(unproven, item);
            if (matched is not null)
            {
                matchedUnproven.Add(matched.Id);
            }

            var category = CategoryOf(item);
            var requirement = matched?.ReviewRequirement ?? RequirementOf(item, category);
            items.Add(new DataGapItem(
                GapId: $"{item.State}:{item.StationId}:{item.SerialNo}:{item.FailureStage ?? "unknown"}:{item.DeviceEventId ?? 0}",
                Category: category,
                StationId: item.StationId,
                StationCode: item.StationCode,
                SerialNo: item.SerialNo ?? "",
                PalletCode: item.PalletCode,
                MonthKey: item.MonthKey,
                TriggerTime: item.OccurredAt ?? matched?.OccurredAt,
                DeviceEventId: item.DeviceEventId ?? matched?.DeviceEventId,
                EventIdentity: item.EventIdentity ?? matched?.EventIdentity,
                SnapshotSha256: matched?.SnapshotSha256,
                Source: item.SpoolFile ?? item.FailureStage ?? item.State.ToString(),
                Reason: item.Reason ?? matched?.Reason,
                Requirement: requirement,
                SuggestedAction: SuggestedActionOf(item, category),
                RecordedAt: item.OccurredAt ?? matched?.RecordedAt ?? DateTime.Now));
        }

        foreach (var evt in unproven)
        {
            if (matchedUnproven.Contains(evt.Id))
            {
                continue;
            }

            items.Add(new DataGapItem(
                GapId: $"unproven:{evt.Id}",
                Category: "无法证明的设备事件",
                StationId: evt.StationId,
                StationCode: evt.StationCode,
                SerialNo: evt.SerialNo,
                PalletCode: evt.PalletCode,
                MonthKey: evt.MonthKey,
                TriggerTime: evt.OccurredAt,
                DeviceEventId: evt.DeviceEventId,
                EventIdentity: evt.EventIdentity,
                SnapshotSha256: evt.SnapshotSha256,
                Source: evt.EmergencyFileId ?? "unproven-device-event",
                Reason: evt.Reason,
                Requirement: evt.ReviewRequirement,
                SuggestedAction: "现场核对设备事件与托盘状态后人工销账，禁止静默放行",
                RecordedAt: evt.RecordedAt));
        }

        items = items
            .GroupBy(item => item.GapId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => item.TriggerTime ?? DateTime.MaxValue)
            .ThenBy(item => item.StationCode, StringComparer.Ordinal)
            .ToList();

        var memoryOnly = items.Count(item => item.Category.Contains("内存保护", StringComparison.Ordinal));
        var unprovenCount = items.Count(item => item.Category.Contains("无法证明", StringComparison.Ordinal));
        var emergency = items.Count(item => item.Category.Contains("应急缓存", StringComparison.Ordinal));
        var manual = items.Count(item => item.Category.Contains("待设备确认", StringComparison.Ordinal)
                                         || item.Category == "需人工核对");
        var quarantined = items.Count(item => item.Category.Contains("隔离", StringComparison.Ordinal));
        var summary = items.Count == 0
            ? "没有待人工确认的数据缺口"
            : $"待人工确认数据缺口 {items.Count} 条（内存保护 {memoryOnly} · 无法证明设备事件 {unprovenCount} · 应急缓存 {emergency} · 待设备确认/人工核对 {manual} · 隔离缓存 {quarantined}）";
        return new DataGapReport(
            DateTime.Now,
            items,
            memoryOnly,
            unprovenCount,
            emergency,
            manual,
            quarantined,
            summary);
    }

    public async Task<string> ExportCsvAsync(CancellationToken cancellationToken = default)
    {
        var report = await BuildAsync(cancellationToken).ConfigureAwait(false);
        var builder = new StringBuilder();
        builder.AppendLine("缺口编号,类别,工站ID,工站,流水号,托盘码,月份,触发时间,设备事件号,事件身份,快照SHA256,来源,原因,人工确认要求,建议操作,记录时间");
        foreach (var item in report.Items)
        {
            builder.AppendLine(string.Join(',',
                Csv(item.GapId),
                Csv(item.Category),
                Csv(item.StationId?.ToString() ?? ""),
                Csv(item.StationCode),
                Csv(item.SerialNo),
                Csv(item.PalletCode),
                Csv(item.MonthKey),
                Csv(item.TriggerTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? ""),
                Csv(item.DeviceEventId?.ToString() ?? ""),
                Csv(item.EventIdentity),
                Csv(item.SnapshotSha256),
                Csv(item.Source),
                Csv(item.Reason),
                Csv(item.Requirement),
                Csv(item.SuggestedAction),
                Csv(item.RecordedAt.ToString("yyyy-MM-dd HH:mm:ss"))));
        }

        return builder.ToString();
    }

    public async Task<string> ExportToFileAsync(string? directory = null, CancellationToken cancellationToken = default)
    {
        var targetDirectory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(_paths.Root, "_meta", "gap-reports")
            : Path.GetFullPath(directory);
        Directory.CreateDirectory(targetDirectory);
        var path = Path.Combine(targetDirectory, $"数据缺口清单_{DateTime.Now:yyyyMMdd_HHmmss_fff}.csv");
        var csv = await ExportCsvAsync(cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken)
            .ConfigureAwait(false);
        return path;
    }

    private static bool NeedsManualConfirmation(CollectionBacklogItem item)
        => item.State is CollectionBacklogState.MemoryOnly or CollectionBacklogState.ManualReview;

    private static UnprovenDeviceEvent? MatchUnproven(IReadOnlyList<UnprovenDeviceEvent> unproven, CollectionBacklogItem item)
    {
        if (item.DeviceEventId is { } eventId)
        {
            var byEvent = unproven.FirstOrDefault(e =>
                e.DeviceEventId == eventId
                && (item.StationId is null || e.StationId == item.StationId));
            if (byEvent is not null)
            {
                return byEvent;
            }
        }

        return unproven.FirstOrDefault(e =>
            string.Equals(e.SerialNo, item.SerialNo, StringComparison.Ordinal)
            && (item.StationId is null || e.StationId == item.StationId));
    }

    private static string CategoryOf(CollectionBacklogItem item)
    {
        if (item.State == CollectionBacklogState.MemoryOnly)
        {
            return "内存保护（未落盘）";
        }

        if (string.Equals(item.FailureStage, "dual_storage_power_loss", StringComparison.Ordinal))
        {
            return "无法证明的设备事件";
        }

        if (string.Equals(item.FailureStage, "spool_quarantine", StringComparison.Ordinal))
        {
            return "破损缓存隔离";
        }

        if (item.FailureStage is not null && item.FailureStage.Contains("emergency", StringComparison.OrdinalIgnoreCase))
        {
            return "应急缓存待人工确认";
        }

        if (string.Equals(item.FailureStage, "device_ack_manual_review", StringComparison.Ordinal))
        {
            return "待设备确认人工核对";
        }

        return "需人工核对";
    }

    private static string RequirementOf(CollectionBacklogItem item, string category)
        => category switch
        {
            "内存保护（未落盘）" => "双持久化与应急缓存均不可用，原始请求仅留在内存且不跨掉电；需立即核对并人工确认设备事件是否可重取",
            "应急缓存待人工确认" => "应急缓存已保存原始快照，但月库与本地缓存曾同时失效；需人工确认设备事件身份后销账",
            "破损缓存隔离" => "缓存文件破损已隔离，原始数据不完整；需人工核对缺口并补录或确认可重取",
            "无法证明的设备事件" => "无法证明原设备事件，必须现场人工核对，禁止静默放行",
            _ => "需现场人工核对设备事件与托盘状态后确认"
        };

    private static string SuggestedActionOf(CollectionBacklogItem item, string category)
        => category switch
        {
            "内存保护（未落盘）" => "立即恢复存储并核对内存保护流水；确认 PLC 是否仍保留该次事件原始值",
            "无法证明的设备事件" => "现场核对设备事件号与托盘状态后人工销账，禁止静默放行",
            "应急缓存待人工确认" => "确认数据库/补传恢复后由系统自动回放入库，并现场核对原事件",
            "破损缓存隔离" => "从隔离区保留证据，人工确认缺口并补录或登记作废",
            "待设备确认人工核对" => "现场确认设备响应码与事件身份后人工解除阻塞",
            _ => "现场核对流水、设备与托盘状态后人工确认"
        };

    private static string Csv(string? value)
    {
        var text = value ?? "";
        if (!text.Contains(',') && !text.Contains('"') && !text.Contains('\r') && !text.Contains('\n'))
        {
            return text;
        }

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
