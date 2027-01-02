using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Web.Services;

public enum MonthlyExportJobStatus
{
    Queued = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Incomplete = 4,
    Failed = 5,
    Cancelled = 6
}

/// <summary>按月分包导出的一个时间片（自然月，起止均含）。</summary>
public sealed record MonthlyExportSlice(DateTime From, DateTime To, string Label);

/// <summary>
/// 按月分包导出请求快照：页面状态在启动后台任务前固化，之后筛选条件、排序或页面刷新都不影响正在运行的导出。
/// </summary>
public sealed class MonthlyQueryExportRequest
{
    public required CollectQueryRequest BaseRequest { get; init; }
    public required IReadOnlyList<MonthlyExportSlice> Slices { get; init; }
    public bool Wide { get; init; }
    public int PartRowLimit { get; init; } = SystemDefaults.ExportRowLimit;
    public required string RangeText { get; init; }
    public required string FilterDescription { get; init; }
    public required string SortDescription { get; init; }
    public string RecipeDescription { get; init; } = CsvMetadataLabels.NotApplicable;
    public required string AuditKey { get; init; }
    public required string AuditFilters { get; init; }
    public required string AuditStationLabel { get; init; }
    public required string StationFileLabel { get; init; }
    public required string FilePrefix { get; init; }
    public required string UserName { get; init; }
}

public sealed record MonthlyExportFileView(string Name, long Rows, long Bytes, string Sha256);

public sealed record MonthlyExportMonthView(
    string Month,
    DateTime From,
    DateTime To,
    int ExpectedRows,
    long ExportedRows,
    bool Complete,
    IReadOnlyList<string> UnavailableMonths,
    IReadOnlyList<MonthlyExportFileView> Files);

public sealed record MonthlyExportJobView(
    string JobId,
    MonthlyExportJobStatus Status,
    bool IsComplete,
    bool IsActive,
    long ExportedRows,
    long ExpectedRows,
    int MonthsTotal,
    int MonthsCompleted,
    string? CurrentMonth,
    int FilesWritten,
    long BytesWritten,
    string? DownloadName,
    string? DownloadUrl,
    string? Error,
    string? Summary,
    IReadOnlyList<string> UnavailableMonths,
    IReadOnlyList<string> IncompleteReasons,
    string UserName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? FinishedAtUtc)
{
    public double Percent => ExpectedRows > 0
        ? Math.Min(100, Math.Round(ExportedRows * 100.0 / ExpectedRows, 1))
        : Status is MonthlyExportJobStatus.Completed or MonthlyExportJobStatus.Incomplete ? 100 : 0;
}

public interface IMonthlyQueryExportService
{
    MonthlyExportJobView Start(MonthlyQueryExportRequest request);
    MonthlyExportJobView? Get(string jobId);
    MonthlyExportJobView? Pause(string jobId);
    MonthlyExportJobView? Resume(string jobId);
    MonthlyExportJobView? Cancel(string jobId);
    MonthlyExportJobView? Retry(string jobId);
    bool TryGetDownload(string jobId, string? userName, bool isAdministrator, out string path, out string downloadName);
}

/// <summary>
/// 查询结果按月分包后台导出：
/// - 每个月从第一条游标起用 NextCursor 持续翻页，不再受单月 ExportRowLimit 截断；
/// - 每满 PartRowLimit 行（默认 10,000）自动拆成 202612_001.csv、202612_002.csv…；
/// - 全部 CSV 与 manifest.json、ExportReport.txt 打入同一个 ZIP，支持暂停、恢复、取消与失败重试；
/// - 任一月份库不可用、出现重复或最终行数与分月命中数不一致时，包内清单与状态都标记为不完整。
/// </summary>
public sealed class MonthlyQueryExportService : IMonthlyQueryExportService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly string _exportRoot;
    private readonly ILogger<MonthlyQueryExportService>? _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public MonthlyQueryExportService(
        IServiceScopeFactory scopeFactory,
        DataRootPaths paths,
        ILogger<MonthlyQueryExportService>? logger = null)
        : this(scopeFactory, Path.Combine(paths.Root, "exports"), logger)
    {
    }

    public MonthlyQueryExportService(
        IServiceScopeFactory scopeFactory,
        string exportRoot,
        ILogger<MonthlyQueryExportService>? logger = null)
    {
        _scopeFactory = scopeFactory;
        _exportRoot = Path.GetFullPath(exportRoot);
        _logger = logger;
    }

    public MonthlyExportJobView Start(MonthlyQueryExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Slices.Count == 0)
        {
            throw new InvalidOperationException("没有可导出的月份区间。");
        }

        if (request.PartRowLimit <= 0)
        {
            throw new InvalidOperationException("导出分片行数上限必须大于 0。");
        }

        CleanupExpiredJobs();
        var jobId = Guid.NewGuid().ToString("N");
        var state = new JobState
        {
            JobId = jobId,
            Request = request,
            Cancellation = new CancellationTokenSource()
        };
        if (!_jobs.TryAdd(jobId, state))
        {
            state.Cancellation.Dispose();
            throw new InvalidOperationException($"导出任务已存在：{jobId}");
        }

        state.RunTask = Task.Run(() => RunJobAsync(state));
        return ToView(state);
    }

    public MonthlyExportJobView? Get(string jobId)
        => _jobs.TryGetValue(jobId, out var state) ? ToView(state) : null;

    public MonthlyExportJobView? Pause(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            if (state.Status is not (MonthlyExportJobStatus.Queued or MonthlyExportJobStatus.Running))
            {
                return ToViewUnsafe(state);
            }

            state.PauseGate.Pause();
            state.Status = MonthlyExportJobStatus.Paused;
            return ToViewUnsafe(state);
        }
    }

    public MonthlyExportJobView? Resume(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            if (state.Status != MonthlyExportJobStatus.Paused)
            {
                return ToViewUnsafe(state);
            }

            state.PauseGate.Resume();
            state.Status = state.StartedAtUtc is null
                ? MonthlyExportJobStatus.Queued
                : MonthlyExportJobStatus.Running;
            return ToViewUnsafe(state);
        }
    }

    public MonthlyExportJobView? Cancel(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            if (IsTerminal(state.Status))
            {
                return ToViewUnsafe(state);
            }
        }

        try
        {
            state.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务恰好在取消前结束并释放了令牌源。
        }

        return ToView(state);
    }

    public MonthlyExportJobView? Retry(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            if (state.Status is not (MonthlyExportJobStatus.Failed or MonthlyExportJobStatus.Cancelled or MonthlyExportJobStatus.Incomplete))
            {
                return null;
            }
        }

        return Start(state.Request);
    }

    public bool TryGetDownload(string jobId, string? userName, bool isAdministrator, out string path, out string downloadName)
    {
        path = "";
        downloadName = "";
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            return false;
        }

        lock (state.SyncRoot)
        {
            if (state.Status is not (MonthlyExportJobStatus.Completed or MonthlyExportJobStatus.Incomplete)
                || string.IsNullOrWhiteSpace(state.OutputPath)
                || string.IsNullOrWhiteSpace(state.DownloadName)
                || !File.Exists(state.OutputPath))
            {
                return false;
            }

            if (!isAdministrator && !string.Equals(state.Request.UserName, userName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            path = state.OutputPath;
            downloadName = state.DownloadName;
            return true;
        }
    }

    private async Task RunJobAsync(JobState state)
    {
        var token = state.Cancellation.Token;
        var acquired = false;
        try
        {
            await _runGate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            lock (state.SyncRoot)
            {
                state.StartedAtUtc = DateTimeOffset.UtcNow;
                if (state.Status == MonthlyExportJobStatus.Queued)
                {
                    state.Status = MonthlyExportJobStatus.Running;
                }
            }

            await ExecuteAsync(state, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(state.WorkDirectory);
            lock (state.SyncRoot)
            {
                state.Status = MonthlyExportJobStatus.Cancelled;
                state.Error = "导出已取消。";
                state.Summary = "导出已取消，未生成导出包。";
                state.OutputPath = null;
                state.DownloadName = null;
                state.FinishedAtUtc = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(state.WorkDirectory);
            _logger?.LogWarning(ex, "按月分包导出任务 {JobId} 失败", state.JobId);
            lock (state.SyncRoot)
            {
                var message = ErrorMessages.ToUserMessage(ex);
                state.Status = MonthlyExportJobStatus.Failed;
                state.Error = message;
                state.Summary = $"导出失败：{message}";
                state.OutputPath = null;
                state.DownloadName = null;
                state.FinishedAtUtc = DateTimeOffset.UtcNow;
            }
        }
        finally
        {
            if (acquired)
            {
                _runGate.Release();
            }

            lock (state.SyncRoot)
            {
                state.FinishedAtUtc ??= DateTimeOffset.UtcNow;
                state.Cancellation.Dispose();
            }

            state.Completion.TrySetResult(ToView(state));
        }
    }

    private async Task ExecuteAsync(JobState state, CancellationToken token)
    {
        var request = state.Request;
        var exportedAt = DateTime.Now;
        var firstFrom = request.Slices[0].From;
        var lastTo = request.Slices[^1].To;
        var workDirectory = Path.Combine(_exportRoot, state.JobId);
        Directory.CreateDirectory(workDirectory);
        state.WorkDirectory = workDirectory;
        var partialZipPath = Path.Combine(workDirectory, $"{state.JobId}.partial.zip");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRuntimeStore>();
        var config = scope.ServiceProvider.GetService<IConfigRepository>();
        var baseMetadata = await CsvExportMetadataFactory.CreateAsync(
            config,
            exportedAt,
            request.RangeText,
            request.FilterDescription,
            request.SortDescription,
            request.RecipeDescription,
            matchedCount: null,
            exportedCount: null,
            truncated: null,
            token).ConfigureAwait(false);

        // 先做一次只计数不取行的探测：既拿到初始总量，也尽早发现不可用/损坏的月库。
        await WaitIfPausedAsync(state, token).ConfigureAwait(false);
        var probe = await store.QueryAsync(
            CloneRequest(request.BaseRequest, firstFrom, lastTo, request.PartRowLimit, afterCursor: null, includeTagValues: false, takeOverride: 0),
            token).ConfigureAwait(false);
        AbsorbAvailability(state, probe.UnavailableMonths, probe.Issues);
        lock (state.SyncRoot)
        {
            state.ExpectedRows = probe.Total;
        }

        var months = new List<MonthlyExportMonthView>();
        var seenKeys = new HashSet<RecordKey>();
        long duplicateSkipped = 0;
        var totalFiles = 0;
        long totalBytes = 0;
        string finalPath;
        string finalName;
        long expectedTotal;
        long exportedTotal;
        bool complete;
        List<string> distinctReasons;
        List<string> totalUnavailable;

        {
            await using var zipStream = new FileStream(partialZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true);
            using var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var slice in request.Slices)
            {
                await WaitIfPausedAsync(state, token).ConfigureAwait(false);
                lock (state.SyncRoot)
                {
                    state.CurrentMonth = slice.Label;
                }

                var sliceUnavailable = new List<string>();
                var sliceFiles = new List<MonthlyExportFileView>();
                var sliceExpected = 0;
                long sliceExported = 0;
                var sliceDuplicates = 0;
                var partNumber = 0;
                string? afterCursor = null;
                var sliceLabel = SafeToken(slice.Label);
                var sliceAuditKey = $"{slice.From:yyyy-MM-dd HH:mm:ss.fffffff}~{slice.To:yyyy-MM-dd HH:mm:ss.fffffff}";

                var monthExhausted = false;
                while (!monthExhausted)
                {
                    var uniqueItems = new List<CollectRecordListItem>();
                    while (uniqueItems.Count < request.PartRowLimit)
                    {
                        await WaitIfPausedAsync(state, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        var take = Math.Min(
                            RuntimeQueryService.MaxSafePageSize,
                            request.PartRowLimit - uniqueItems.Count);
                        var pageRequest = CloneRequest(
                            request.BaseRequest,
                            slice.From,
                            slice.To,
                            take,
                            afterCursor,
                            includeTagValues: request.Wide,
                            takeOverride: null);
                        var page = await store.QueryAsync(pageRequest, token).ConfigureAwait(false);
                        AbsorbAvailability(state, page.UnavailableMonths, page.Issues);
                        foreach (var month in page.UnavailableMonths)
                        {
                            if (!sliceUnavailable.Contains(month, StringComparer.Ordinal))
                            {
                                sliceUnavailable.Add(month);
                            }
                        }

                        if (afterCursor is null)
                        {
                            sliceExpected = page.Total;
                        }

                        if (page.Items.Count == 0)
                        {
                            monthExhausted = true;
                            break;
                        }

                        foreach (var item in page.Items)
                        {
                            token.ThrowIfCancellationRequested();
                            var key = new RecordKey(item.MonthKey, item.Record.Id);
                            if (seenKeys.Add(key))
                            {
                                uniqueItems.Add(item);
                            }
                            else
                            {
                                duplicateSkipped++;
                                sliceDuplicates++;
                            }
                        }

                        if (page.NextCursor is null)
                        {
                            monthExhausted = true;
                            break;
                        }

                        if (string.Equals(page.NextCursor, afterCursor, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException($"月份 {slice.Label} 的查询游标未推进，已终止导出以避免死循环。");
                        }

                        afterCursor = page.NextCursor;
                        await Task.Yield();
                    }

                    if (uniqueItems.Count > 0)
                    {
                        await WaitIfPausedAsync(state, token).ConfigureAwait(false);
                        partNumber++;
                        var fileName = $"{sliceLabel}_{partNumber:000}.csv";
                        var incompleteSoFar = HasUnavailable(state);
                        var partFilters =
                            $"{request.FilterDescription};month={sliceLabel};part={partNumber:000};" +
                            $"wide={(request.Wide ? "是" : "否")};pack=monthly";
                        var mountedMetadata = baseMetadata with
                        {
                            Filters = partFilters,
                            MatchedCount = sliceExpected,
                            ExportedCount = uniqueItems.Count,
                            Truncated = incompleteSoFar
                        };
                        var context =
                            $"区间（含起止）={sliceAuditKey};工站={request.AuditStationLabel};{request.AuditFilters};" +
                            $"month={sliceLabel};part={partNumber:000};导出时间={exportedAt:yyyy-MM-dd HH:mm:ss};" +
                            $"命中={sliceExpected};导出={uniqueItems.Count};截断={(incompleteSoFar ? "是" : "否")}";
                        var includeWorkOrder = QueryCsvFormatter.HasWorkOrderBinding(uniqueItems);
                        var tagColumns = request.Wide ? QueryCsvFormatter.CollectTagColumns(uniqueItems) : [];
                        var headers = QueryCsvFormatter.BuildHeaders(request.Wide, includeWorkOrder, tagColumns);
                        var csv = CsvExporter.BuildWithMetadata(
                            mountedMetadata,
                            headers,
                            uniqueItems.Select(item => QueryCsvFormatter.BuildRow(item, request.Wide, includeWorkOrder, tagColumns, context)));
                        var bytes = EncodeCsvWithBom(csv);
                        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        var entry = zip.CreateEntry(fileName, CompressionLevel.Optimal);
                        entry.LastWriteTime = DateTimeOffset.Now;
                        await using (var entryStream = entry.Open())
                        {
                            await entryStream.WriteAsync(bytes, token).ConfigureAwait(false);
                        }

                        var fileInfo = new MonthlyExportFileView(fileName, uniqueItems.Count, bytes.Length, sha256);
                        sliceFiles.Add(fileInfo);
                        sliceExported += uniqueItems.Count;
                        totalFiles++;
                        totalBytes += bytes.Length;
                        lock (state.SyncRoot)
                        {
                            state.ExportedRows += uniqueItems.Count;
                            state.FilesWritten++;
                            state.BytesWritten += bytes.Length;
                        }
                    }
                    else
                    {
                        break;
                    }
                }

                var sliceComplete = sliceUnavailable.Count == 0 && sliceDuplicates == 0 && sliceExported == sliceExpected;
                months.Add(new MonthlyExportMonthView(
                    slice.Label,
                    slice.From,
                    slice.To,
                    sliceExpected,
                    sliceExported,
                    sliceComplete,
                    sliceUnavailable.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                    sliceFiles));
                lock (state.SyncRoot)
                {
                    state.MonthsCompleted++;
                }
            }

            var unavailableMonths = SnapshotUnavailable(state);
            expectedTotal = months.Sum(m => (long)m.ExpectedRows);
            exportedTotal = months.Sum(m => m.ExportedRows);
            var missing = Math.Max(0, expectedTotal - exportedTotal);
            var extra = Math.Max(0, exportedTotal - expectedTotal);
            var reasons = new List<string>();
            if (unavailableMonths.Count > 0)
            {
                reasons.Add($"月份库不可用：{string.Join("、", unavailableMonths)}");
            }

            if (duplicateSkipped > 0)
            {
                reasons.Add($"检测到 {duplicateSkipped:N0} 条重复记录，已跳过");
            }

            foreach (var month in months.Where(m => !m.Complete))
            {
                if (month.UnavailableMonths.Count > 0)
                {
                    reasons.Add($"月份 {month.Month} 受不可用月库影响：{string.Join("、", month.UnavailableMonths)}");
                }
                else if (month.ExportedRows != month.ExpectedRows)
                {
                    reasons.Add($"月份 {month.Month} 预期 {month.ExpectedRows:N0} 条、实际导出 {month.ExportedRows:N0} 条");
                }
            }

            if (missing > 0)
            {
                reasons.Add($"缺失 {missing:N0} 条记录");
            }

            if (extra > 0)
            {
                reasons.Add($"多出 {extra:N0} 条记录");
            }

            distinctReasons = reasons.Distinct(StringComparer.Ordinal).ToList();
            complete = distinctReasons.Count == 0;
            totalUnavailable = months
                .SelectMany(m => m.UnavailableMonths)
                .Concat(unavailableMonths)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            var manifest = new
            {
                formatVersion = 1,
                product = "DataTrace",
                jobId = state.JobId,
                generatedAtUtc = DateTimeOffset.UtcNow,
                complete,
                status = complete ? "complete" : "incomplete",
                incompleteReasons = distinctReasons,
                unavailableMonths = totalUnavailable,
                queryRange = request.RangeText,
                from = firstFrom,
                to = lastTo,
                filters = request.FilterDescription,
                sort = request.SortDescription,
                wide = request.Wide,
                partRowLimit = request.PartRowLimit,
                expectedRows = expectedTotal,
                exportedRows = exportedTotal,
                missingRows = missing,
                extraRows = extra,
                duplicateRowsSkipped = duplicateSkipped,
                configVersion = baseMetadata.ConfigVersion,
                softwareVersion = baseMetadata.SoftwareVersion,
                userName = request.UserName,
                months = months.Select(m => new
                {
                    month = m.Month,
                    from = m.From,
                    to = m.To,
                    expectedRows = m.ExpectedRows,
                    exportedRows = m.ExportedRows,
                    complete = m.Complete,
                    unavailableMonths = m.UnavailableMonths,
                    files = m.Files.Select(f => new
                    {
                        name = f.Name,
                        rows = f.Rows,
                        bytes = f.Bytes,
                        sha256 = f.Sha256
                    }).ToList()
                }).ToList()
            };
            var manifestJson = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
            var report = BuildReport(
                state.JobId,
                exportedAt,
                complete,
                distinctReasons,
                request,
                expectedTotal,
                exportedTotal,
                missing,
                extra,
                duplicateSkipped,
                totalUnavailable,
                months,
                baseMetadata);
            await AddTextEntryAsync(zip, "manifest.json", manifestJson, token).ConfigureAwait(false);
            await AddTextEntryAsync(zip, "ExportReport.txt", report, token).ConfigureAwait(false);

            finalName = BuildDownloadName(request, firstFrom, lastTo, complete);
            finalPath = Path.Combine(workDirectory, finalName);
        }

        // ZipArchive/FileStream 已释放，中央目录写完并关闭句柄后才能改名。
        File.Move(partialZipPath, finalPath, overwrite: true);
        lock (state.SyncRoot)
        {
            state.ExpectedRows = expectedTotal;
            state.ExportedRows = exportedTotal;
            state.FilesWritten = totalFiles;
            state.BytesWritten = totalBytes;
            state.OutputPath = finalPath;
            state.DownloadName = finalName;
            state.UnavailableMonths.Clear();
            state.UnavailableMonths.AddRange(totalUnavailable);
            state.IncompleteReasons.Clear();
            state.IncompleteReasons.AddRange(distinctReasons);
            state.Status = complete ? MonthlyExportJobStatus.Completed : MonthlyExportJobStatus.Incomplete;
            state.Summary = complete
                ? $"导出包已生成：{totalFiles} 个分片，共 {exportedTotal:N0} 条记录"
                : $"导出包已生成但不完整（{string.Join("；", distinctReasons)}）：{totalFiles} 个分片，共 {exportedTotal:N0} 条记录";
        }

        await TryWriteAuditAsync(scope, state, request, totalFiles, exportedTotal, expectedTotal, complete, totalUnavailable).ConfigureAwait(false);
    }

    private static async Task AddTextEntryAsync(ZipArchive zip, string name, string content, CancellationToken token)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = DateTimeOffset.Now;
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        await using var stream = entry.Open();
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    private static async Task TryWriteAuditAsync(
        AsyncServiceScope scope,
        JobState state,
        MonthlyQueryExportRequest request,
        int files,
        long exported,
        long expected,
        bool complete,
        IReadOnlyList<string> unavailable)
    {
        try
        {
            var audit = scope.ServiceProvider.GetService<IAuditLogger>();
            if (audit is null)
            {
                return;
            }

            var details = $"{request.AuditFilters};files={files};exported={exported};total={expected};" +
                          $"complete={(complete ? "是" : "否")}" +
                          (unavailable.Count > 0 ? $";unavailable={string.Join(",", unavailable)}" : "");
            await audit.WriteAsync(
                request.UserName,
                "Export",
                "Query",
                request.AuditKey,
                null,
                details,
                CancellationToken.None,
                outcome: complete ? "Success" : "Incomplete",
                source: "Blazor Server UI",
                correlationId: state.JobId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            state.Error = $"导出行为已执行，但审计留痕失败：{ErrorMessages.ToUserMessage(ex)}";
        }
    }

    private static byte[] EncodeCsvWithBom(string csv)
    {
        var body = Encoding.UTF8.GetBytes(csv);
        var bytes = new byte[body.Length + 3];
        bytes[0] = 0xEF;
        bytes[1] = 0xBB;
        bytes[2] = 0xBF;
        Buffer.BlockCopy(body, 0, bytes, 3, body.Length);
        return bytes;
    }

    private static string BuildDownloadName(MonthlyQueryExportRequest request, DateTime firstFrom, DateTime lastTo, bool complete)
    {
        var station = SafeToken(request.StationFileLabel);
        var range = request.Slices.Count == 1
            ? SafeToken(request.Slices[0].Label)
            : $"{firstFrom:yyyyMM}-{lastTo:yyyyMM}";
        return $"{request.FilePrefix}_{station}_{range}{(complete ? "" : "_incomplete")}.zip";
    }

    private static string SafeToken(string? value)
    {
        var token = new string((value ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(40).ToArray());
        return string.IsNullOrWhiteSpace(token) ? "all-stations" : token;
    }

    private static string BuildReport(
        string jobId,
        DateTime exportedAt,
        bool complete,
        IReadOnlyList<string> reasons,
        MonthlyQueryExportRequest request,
        long expected,
        long exported,
        long missing,
        long extra,
        long duplicateSkipped,
        IReadOnlyList<string> unavailable,
        IReadOnlyList<MonthlyExportMonthView> months,
        CsvExportMetadata metadata)
    {
        var builder = new StringBuilder();
        builder.AppendLine("DataTrace 按月分包导出报告");
        builder.AppendLine("========================================");
        builder.AppendLine($"导出任务：{jobId}");
        builder.AppendLine($"生成时间：{exportedAt:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine($"导出状态：{(complete ? "完整" : "不完整")}");
        if (!complete)
        {
            builder.AppendLine($"不完整原因：{string.Join("；", reasons)}");
        }

        builder.AppendLine($"查询区间：{request.RangeText}");
        builder.AppendLine($"筛选条件：{request.FilterDescription}");
        builder.AppendLine($"排序条件：{request.SortDescription}");
        builder.AppendLine($"导出类型：{(request.Wide ? "宽表（含点位值）" : "标准")}");
        builder.AppendLine($"分片上限：{request.PartRowLimit:N0} 条/文件");
        builder.AppendLine($"预期记录数：{expected:N0}");
        builder.AppendLine($"实际导出记录数：{exported:N0}");
        builder.AppendLine($"缺失记录数：{missing:N0}");
        builder.AppendLine($"多出记录数：{extra:N0}");
        builder.AppendLine($"重复跳过记录数：{duplicateSkipped:N0}");
        builder.AppendLine($"不可用月库：{(unavailable.Count == 0 ? "无" : string.Join("、", unavailable))}");
        builder.AppendLine($"配置版本：{metadata.ConfigVersion}");
        builder.AppendLine($"软件版本：{metadata.SoftwareVersion}");
        builder.AppendLine($"导出用户：{request.UserName}");
        builder.AppendLine();
        builder.AppendLine("月份明细：");
        foreach (var month in months)
        {
            builder.AppendLine(
                $"- {month.Month}（{month.From:yyyy-MM-dd HH:mm:ss} ~ {month.To:yyyy-MM-dd HH:mm:ss}）：" +
                $"预期 {month.ExpectedRows:N0} 条，导出 {month.ExportedRows:N0} 条，" +
                $"状态 {(month.Complete ? "完整" : "不完整")}，文件 {month.Files.Count} 个" +
                (month.UnavailableMonths.Count > 0 ? $"，不可用月库 {string.Join("、", month.UnavailableMonths)}" : ""));
            foreach (var file in month.Files)
            {
                builder.AppendLine($"    - {file.Name}：{file.Rows:N0} 条，{file.Bytes:N0} 字节，SHA256 {file.Sha256}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("说明：CSV 为 UTF-8 BOM 编码，每个文件首部含导出元数据；完整性与校验值见 manifest.json。");
        if (!complete)
        {
            builder.AppendLine("注意：本次导出不完整，禁止将其作为完整数据集使用。");
        }

        return builder.ToString();
    }

    private void AbsorbAvailability(JobState state, IReadOnlyList<string> unavailableMonths, IReadOnlyList<MonthQueryIssue> issues)
    {
        if (unavailableMonths.Count == 0 && issues.Count == 0)
        {
            return;
        }

        lock (state.SyncRoot)
        {
            foreach (var month in unavailableMonths)
            {
                if (!state.UnavailableMonths.Contains(month, StringComparer.Ordinal))
                {
                    state.UnavailableMonths.Add(month);
                }
            }

            foreach (var issue in issues)
            {
                if (!state.UnavailableMonths.Contains(issue.MonthKey, StringComparer.Ordinal))
                {
                    state.UnavailableMonths.Add(issue.MonthKey);
                }
            }
        }
    }

    private static bool HasUnavailable(JobState state)
    {
        lock (state.SyncRoot)
        {
            return state.UnavailableMonths.Count > 0;
        }
    }

    private static List<string> SnapshotUnavailable(JobState state)
    {
        lock (state.SyncRoot)
        {
            return state.UnavailableMonths
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
        }
    }

    private static async Task WaitIfPausedAsync(JobState state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!state.PauseGate.IsPaused)
        {
            return;
        }

        lock (state.SyncRoot)
        {
            state.Status = MonthlyExportJobStatus.Paused;
        }

        await state.PauseGate.WaitAsync(token).ConfigureAwait(false);
        lock (state.SyncRoot)
        {
            if (state.Status == MonthlyExportJobStatus.Paused)
            {
                state.Status = MonthlyExportJobStatus.Running;
            }
        }

        token.ThrowIfCancellationRequested();
    }

    private static CollectQueryRequest CloneRequest(
        CollectQueryRequest source,
        DateTime from,
        DateTime to,
        int take,
        string? afterCursor,
        bool includeTagValues,
        int? takeOverride)
        => new()
        {
            From = from,
            To = to,
            PalletCode = source.PalletCode,
            SerialNo = source.SerialNo,
            StationId = source.StationId,
            StationIds = source.StationIds,
            Judgement = source.Judgement,
            DurationMinMs = source.DurationMinMs,
            DurationMaxMs = source.DurationMaxMs,
            OnlyOutOfLimit = source.OnlyOutOfLimit,
            OutOfLimitTagName = source.OutOfLimitTagName,
            OnlyWarning = source.OnlyWarning,
            WarningTagName = source.WarningTagName,
            IncludeTagValues = includeTagValues,
            ResultCode = source.ResultCode,
            RecipeCode = source.RecipeCode,
            RecipeCodes = source.RecipeCodes,
            WorkOrderId = source.WorkOrderId,
            WorkOrderCode = source.WorkOrderCode,
            WorkOrderMatchMode = source.WorkOrderMatchMode,
            InferredWorkOrderRecipeCode = source.InferredWorkOrderRecipeCode,
            InferredWorkOrderFrom = source.InferredWorkOrderFrom,
            InferredWorkOrderTo = source.InferredWorkOrderTo,
            Skip = 0,
            Take = takeOverride ?? take,
            AfterCursor = afterCursor,
            SortBy = source.SortBy,
            SortDescending = source.SortDescending,
            BusinessTimeZoneId = source.BusinessTimeZoneId
        };

    private static bool IsTerminal(MonthlyExportJobStatus status)
        => status is MonthlyExportJobStatus.Completed
            or MonthlyExportJobStatus.Incomplete
            or MonthlyExportJobStatus.Failed
            or MonthlyExportJobStatus.Cancelled;

    private static MonthlyExportJobView ToView(JobState state)
    {
        lock (state.SyncRoot)
        {
            return ToViewUnsafe(state);
        }
    }

    private static MonthlyExportJobView ToViewUnsafe(JobState state)
    {
        var isActive = !IsTerminal(state.Status);
        var downloadUrl = state.Status is MonthlyExportJobStatus.Completed or MonthlyExportJobStatus.Incomplete
                          && !string.IsNullOrWhiteSpace(state.OutputPath)
            ? $"/query-export/{state.JobId}"
            : null;
        return new MonthlyExportJobView(
            state.JobId,
            state.Status,
            state.Status == MonthlyExportJobStatus.Completed,
            isActive,
            state.ExportedRows,
            state.ExpectedRows,
            state.Request.Slices.Count,
            state.MonthsCompleted,
            state.CurrentMonth,
            state.FilesWritten,
            state.BytesWritten,
            state.DownloadName,
            downloadUrl,
            state.Error,
            state.Summary,
            state.UnavailableMonths.ToList(),
            state.IncompleteReasons.ToList(),
            state.Request.UserName,
            state.CreatedAtUtc,
            state.StartedAtUtc,
            state.FinishedAtUtc);
    }

    private void CleanupExpiredJobs()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
        foreach (var entry in _jobs.ToArray())
        {
            if (entry.Value.CreatedAtUtc > cutoff)
            {
                continue;
            }

            lock (entry.Value.SyncRoot)
            {
                if (!IsTerminal(entry.Value.Status))
                {
                    continue;
                }
            }

            if (_jobs.TryRemove(entry.Key, out var removed))
            {
                TryDeleteDirectory(removed.WorkDirectory);
                removed.Cancellation.Dispose();
            }
        }

        try
        {
            if (Directory.Exists(_exportRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(_exportRoot))
                {
                    var name = Path.GetFileName(directory);
                    if (_jobs.ContainsKey(name))
                    {
                        continue;
                    }

                    if (Directory.GetLastWriteTimeUtc(directory) < cutoff.UtcDateTime)
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
            }
        }
        catch
        {
            // 过期清理失败不影响新导出。
        }
    }

    private static void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 清理尽力而为。
        }
    }

    private readonly record struct RecordKey(string MonthKey, long Id);

    private sealed class JobState
    {
        public required string JobId { get; init; }
        public required MonthlyQueryExportRequest Request { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }
        public PauseGate PauseGate { get; } = new();
        public object SyncRoot { get; } = new();
        public TaskCompletionSource<MonthlyExportJobView> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task RunTask { get; set; } = Task.CompletedTask;
        public MonthlyExportJobStatus Status { get; set; } = MonthlyExportJobStatus.Queued;
        public long ExportedRows { get; set; }
        public long ExpectedRows { get; set; }
        public int MonthsCompleted { get; set; }
        public string? CurrentMonth { get; set; }
        public int FilesWritten { get; set; }
        public long BytesWritten { get; set; }
        public string? OutputPath { get; set; }
        public string? DownloadName { get; set; }
        public string? Error { get; set; }
        public string? Summary { get; set; }
        public List<string> UnavailableMonths { get; } = [];
        public List<string> IncompleteReasons { get; } = [];
        public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public string? WorkDirectory { get; set; }
    }

    private sealed class PauseGate
    {
        private readonly object _sync = new();
        private TaskCompletionSource _resume = Completed();
        private bool _paused;

        public bool IsPaused
        {
            get
            {
                lock (_sync)
                {
                    return _paused;
                }
            }
        }

        public void Pause()
        {
            lock (_sync)
            {
                if (_paused)
                {
                    return;
                }

                _paused = true;
                _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (!_paused)
                {
                    return;
                }

                _paused = false;
                _resume.TrySetResult();
            }
        }

        public Task WaitAsync(CancellationToken token)
        {
            Task wait;
            lock (_sync)
            {
                if (!_paused)
                {
                    return Task.CompletedTask;
                }

                wait = _resume.Task;
            }

            return wait.WaitAsync(token);
        }

        private static TaskCompletionSource Completed()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }
    }
}
