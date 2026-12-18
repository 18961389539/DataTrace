using System.Globalization;
using System.Text.Json;

namespace DataTrace.Application.Reporting;

/// <summary>
/// 导出时的完整查询上下文：区间、工站、型号、点位、配置版本与发起人。
/// 导出任务、PDF 文件和审计摘要都保存它，保证事后能还原“这份文件按什么条件生成”。
/// </summary>
public sealed record ReportExportContext
{
    public string ReportKind { get; init; } = "ReportPdf";
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int? StationId { get; init; }
    public string StationText { get; init; } = "";
    public string? RecipeCode { get; init; }
    public string RecipeText { get; init; } = "";
    public int? TagId { get; init; }
    public string TagText { get; init; } = "";
    public int ConfigVersion { get; init; }
    public string RequestedBy { get; init; } = "";
    public DateTime RequestedAt { get; init; }
    public string? QueryUrl { get; init; }
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string Describe()
    {
        var extra = Extra.Count == 0
            ? ""
            : ";" + string.Join(",", Extra.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        var url = string.IsNullOrWhiteSpace(QueryUrl) ? "" : $";url={QueryUrl}";
        var station = StationId?.ToString(CultureInfo.InvariantCulture) ?? "all";
        var recipe = RecipeCode switch
        {
            null => "all",
            "" => "none",
            _ => RecipeCode
        };
        var tag = TagId?.ToString(CultureInfo.InvariantCulture) ?? "-";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"from={From:yyyy-MM-dd HH:mm:ss};to={To:yyyy-MM-dd HH:mm:ss};station={station}({StationText});recipe={recipe}({RecipeText});tag={tag}({TagText});configVersion=v{ConfigVersion};requestedBy={RequestedBy};requestedAt={RequestedAt:yyyy-MM-dd HH:mm:ss}{extra}{url}");
    }

    public string ToJson() => JsonSerializer.Serialize(this);
}

/// <summary>导出文件生成版本：包含配置版本、生成时间与任务号，写入 PDF 与审计便于追溯。</summary>
public static class ReportExportGeneration
{
    public static string Create(ReportExportContext context, DateTime generatedAt, string jobId)
    {
        var suffix = string.IsNullOrWhiteSpace(jobId) ? "inline" : jobId[..Math.Min(8, jobId.Length)];
        return string.Create(
            CultureInfo.InvariantCulture,
            $"rpt-{generatedAt:yyyyMMdd-HHmmss}-v{context.ConfigVersion}-{suffix}");
    }
}

public sealed class ReportExportOptions
{
    public const string SectionName = "Reporting:Export";

    /// <summary>估算行数达到该阈值时转入后台导出任务，避免长请求占住 Blazor circuit。</summary>
    public int LargeReportRowThreshold { get; init; } = 2000;

    /// <summary>同时执行的导出一共最多几个；多个用户同时点导出也不会无限吃内存。</summary>
    public int MaxConcurrentJobs { get; init; } = 2;

    /// <summary>排队中 + 执行中的导出任务上限，超过直接拒绝并提示稍后重试。</summary>
    public int MaxQueuedJobs { get; init; } = 8;

    /// <summary>单个导出文件的最大字节数。</summary>
    public long MaxJobOutputBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>所有未取走导出结果占用的内存上限。</summary>
    public long MaxRetainedBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>导出结果保留秒数，超时未下载自动释放内存。</summary>
    public int RetentionSeconds { get; init; } = 300;

    public ReportExportOptions Normalize() => new()
    {
        LargeReportRowThreshold = Math.Clamp(LargeReportRowThreshold, 1, 10_000_000),
        MaxConcurrentJobs = Math.Clamp(MaxConcurrentJobs, 1, 32),
        MaxQueuedJobs = Math.Clamp(MaxQueuedJobs, 1, 256),
        MaxJobOutputBytes = Math.Clamp(MaxJobOutputBytes, 1024, 1024L * 1024 * 1024),
        MaxRetainedBytes = Math.Clamp(MaxRetainedBytes, 1024, 4L * 1024 * 1024 * 1024),
        RetentionSeconds = Math.Clamp(RetentionSeconds, 10, 86400)
    };
}

public enum ReportExportState
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4,
    Rejected = 5
}

public sealed record ReportExportProgress(int Percent, string Stage, DateTime UpdatedAt);

public sealed record ReportExportJobSnapshot(
    string JobId,
    string ReportKind,
    string RequestedBy,
    ReportExportContext Context,
    ReportExportState State,
    ReportExportProgress Progress,
    string? Error,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string GenerationVersion,
    int? ResultBytes,
    bool IsBackground,
    bool ResultTaken);

public sealed record ReportExportRequest
{
    public required ReportExportContext Context { get; init; }
    public string FileName { get; init; } = "";
    public int EstimatedRows { get; init; }
    public bool Background { get; init; }
    public string? GenerationVersion { get; init; }
}

public sealed record ReportExportWorkItem(string JobId, string GenerationVersion, ReportExportContext Context);

public delegate Task<byte[]> ReportExportWork(
    ReportExportWorkItem item,
    IProgress<ReportExportProgress> progress,
    CancellationToken cancellationToken);

public sealed record ReportExportResult(
    string JobId,
    string FileName,
    string GenerationVersion,
    ReportExportContext Context,
    byte[] Content);

public sealed record ReportExportQueueStatus(
    int Running,
    int Queued,
    int RetainedJobs,
    long RetainedBytes,
    long MaxRetainedBytes,
    long MaxJobOutputBytes,
    int MaxConcurrentJobs,
    int MaxQueuedJobs);

public interface IReportExportQueue
{
    /// <summary>
    /// 提交导出。估算行数较大时应设置 Background=true：立即返回 Queued 任务，
    /// 由后台并发受限的工作线程执行；小任务可直接等待完成。
    /// 队列已满时返回 Rejected 快照而不是继续堆积任务。
    /// </summary>
    Task<ReportExportJobSnapshot> SubmitAsync(
        ReportExportRequest request,
        ReportExportWork work,
        CancellationToken cancellationToken = default);

    ReportExportJobSnapshot? GetJob(string jobId);

    /// <summary>按发起人查询，避免一个用户读取另一个用户的导出进度或结果。</summary>
    ReportExportJobSnapshot? GetJobForUser(string jobId, string userName);

    /// <summary>取走已完成的结果；取走后立即释放其占用的内存配额。</summary>
    bool TryTakeResult(string jobId, string userName, out ReportExportResult? result);

    bool Cancel(string jobId, string userName);

    bool IsLargeReport(long estimatedRows);

    ReportExportQueueStatus GetStatus();
}
