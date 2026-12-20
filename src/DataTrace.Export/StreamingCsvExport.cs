using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DataTrace.Export;

internal static class ExportRoles
{
    public const string Administrator = "Administrator";
    public const string Engineer = "Engineer";
    public const string Operator = "Operator";
}

/// <summary>CSV 公式注入防护：对可能被 Excel 解释为公式的文本前置单引号，同时保留合法负数与科学计数。</summary>
public static class CsvFormulaGuard
{
    public static string Sanitize(string? value, bool enabled = true)
    {
        var text = value ?? "";
        if (!enabled || text.Length == 0)
        {
            return text;
        }

        var first = text[0];
        if (first is '=' or '+' or '@' or '\t' or '\r')
        {
            return "'" + text;
        }
        if (first == '-' && !IsPlainNumber(text))
        {
            return "'" + text;
        }
        return text;
    }

    private static bool IsPlainNumber(string text)
    {
        if (text.Length < 2)
        {
            return false;
        }
        var hasDigit = false;
        var dots = 0;
        for (var i = 1; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsAsciiDigit(ch))
            {
                hasDigit = true;
            }
            else if (ch == '.' && ++dots == 1)
            {
                // 小数
            }
            else if (ch is 'e' or 'E' or '+' or '-' && i > 1)
            {
                // 科学计数法指数部分
            }
            else
            {
                return false;
            }
        }
        return hasDigit;
    }
}

public enum ExportFieldSensitivity
{
    Public = 0,
    Operator = 1,
    Engineer = 2,
    Administrator = 3,
    InternalOnly = 4
}

/// <summary>导出敏感字段权限策略：按角色过滤列，凭据/令牌/内部路径永不导出，隐私与 IP 按权限决定是否可见。</summary>
public static class CsvFieldAccessPolicy
{
    private static readonly HashSet<string> InternalFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "passwordhash", "secret", "clientsecret",
        "token", "accesstoken", "refreshtoken", "apitoken", "apikey", "api_key",
        "connectionstring", "credential", "credentials", "plccredential", "plcpassword",
        "certificatepassword", "certpassword", "privatekey", "securitystamp",
        "path", "filepath", "archivepath", "backuppath", "datapath", "dataroot",
        "configpath", "logpath", "storagepath", "sourcepath", "fullpath"
    };

    private static readonly HashSet<string> AdminFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "sourceip", "clientip", "remoteip", "email", "phone", "mobile", "idcard", "identitynumber", "realname"
    };

    private static readonly HashSet<string> EngineerFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "plcaddress", "plcendpoint", "connectionfingerprint", "certificatethumbprint"
    };

    private static readonly HashSet<string> OperatorFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "operatornotes", "shifthandover"
    };

    public static ExportFieldSensitivity Classify(string? header)
    {
        var normalized = Normalize(header);
        if (normalized.Length == 0)
        {
            return ExportFieldSensitivity.Public;
        }
        if (InternalFields.Contains(normalized))
        {
            return ExportFieldSensitivity.InternalOnly;
        }
        if (AdminFields.Contains(normalized))
        {
            return ExportFieldSensitivity.Administrator;
        }
        if (EngineerFields.Contains(normalized))
        {
            return ExportFieldSensitivity.Engineer;
        }
        if (OperatorFields.Contains(normalized))
        {
            return ExportFieldSensitivity.Operator;
        }
        return ExportFieldSensitivity.Public;
    }

    public static bool IsVisible(string? header, IEnumerable<string>? roles)
    {
        var classification = Classify(header);
        if (classification == ExportFieldSensitivity.InternalOnly)
        {
            return false;
        }
        var set = new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)), StringComparer.OrdinalIgnoreCase);
        var admin = set.Contains(ExportRoles.Administrator);
        var engineer = admin || set.Contains(ExportRoles.Engineer);
        var operatorRole = engineer || set.Contains(ExportRoles.Operator);
        return classification switch
        {
            ExportFieldSensitivity.Public => true,
            ExportFieldSensitivity.Operator => operatorRole,
            ExportFieldSensitivity.Engineer => engineer,
            ExportFieldSensitivity.Administrator => admin,
            _ => false
        };
    }

    public static IReadOnlyList<int> VisibleColumnIndexes(IReadOnlyList<string> headers, IEnumerable<string>? roles)
    {
        var result = new List<int>();
        for (var i = 0; i < headers.Count; i++)
        {
            if (IsVisible(headers[i], roles))
            {
                result.Add(i);
            }
        }
        return result;
    }

    public static IReadOnlyList<string> FilterHeaders(IReadOnlyList<string> headers, IEnumerable<string>? roles)
        => VisibleColumnIndexes(headers, roles).Select(i => headers[i]).ToList();

    /// <summary>对保留列的值做脱敏：即使管理员可导出 IP，也只导出网段；隐私字段统一掩码。</summary>
    public static string? MaskValue(string? header, string? value, IEnumerable<string>? roles)
    {
        if (!IsVisible(header, roles) || string.IsNullOrEmpty(value))
        {
            return value;
        }
        var normalized = Normalize(header);
        if (normalized.Contains("email", StringComparison.OrdinalIgnoreCase))
        {
            var at = value.IndexOf('@');
            return at > 0 && at < value.Length - 1 ? value[..1] + "***@" + value[(at + 1)..] : "***";
        }
        if (normalized.Contains("phone", StringComparison.OrdinalIgnoreCase) || normalized.Contains("mobile", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
            return digits.Length >= 7 ? $"{digits[..3]}****{digits[^2..]}" : "***";
        }
        if (normalized.EndsWith("ip", StringComparison.OrdinalIgnoreCase) && IPAddress.TryParse(value, out var address))
        {
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var parts = value.Split('.');
                return parts.Length == 4 ? $"{parts[0]}.{parts[1]}.*.*" : "***";
            }
            return "***";
        }
        return value;
    }

    private static string Normalize(string? name)
        => string.IsNullOrWhiteSpace(name) ? "" : name.Replace("_", "").Replace("-", "").Trim();
}

public sealed record CsvStreamExportOptions(
    bool IncludeUtf8Bom = true,
    bool PreventFormulaInjection = true,
    bool FilterSensitiveColumns = true,
    IReadOnlyList<string>? Roles = null,
    int ProgressEveryRows = 1000,
    string NewLine = "\n");

public sealed record CsvStreamExportProgress(long ProcessedRows, long? TotalRows, double? Percent);

public sealed record CsvStreamExportResult(
    long ExportedRows,
    long BytesWritten,
    IReadOnlyList<string> ExportedHeaders,
    bool BomWritten,
    bool Cancelled = false);

/// <summary>流式 CSV 导出器：边读边写，支持 BOM 开关、公式注入防护、字段级权限过滤、进度与取消。</summary>
public static class CsvStreamExporter
{
    public static async Task<CsvStreamExportResult> WriteAsync(
        Stream destination,
        CsvExportMetadata metadata,
        IReadOnlyList<string> headers,
        IAsyncEnumerable<IReadOnlyList<string?>> rows,
        CsvStreamExportOptions? options = null,
        IProgress<CsvStreamExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        options ??= new CsvStreamExportOptions();

        var indexes = options.FilterSensitiveColumns
            ? CsvFieldAccessPolicy.VisibleColumnIndexes(headers, options.Roles)
            : Enumerable.Range(0, headers.Count).ToList();
        if (indexes.Count == 0)
        {
            throw new InvalidOperationException("当前角色没有可导出的字段。");
        }

        var exportedHeaders = indexes.Select(i => headers[i]).ToList();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: options.IncludeUtf8Bom);
        var newLine = options.NewLine ?? "\n";
        long rowCount = 0;
        long bytes = 0;
        await using (var writer = new StreamWriter(destination, encoding, 64 * 1024, leaveOpen: true) { NewLine = newLine })
        {
            if (options.IncludeUtf8Bom)
            {
                // StreamWriter 会在首次写入时输出 BOM；先写元数据块确保即使 0 行也有 BOM。
            }

            var metadataBlock = CsvExporter.BuildMetadataBlock(metadata);
            await writer.WriteAsync(metadataBlock.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.WriteLineAsync(CsvExporter.BuildRow(exportedHeaders)).ConfigureAwait(false);

            await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var values = new string?[indexes.Count];
                for (var i = 0; i < indexes.Count; i++)
                {
                    var index = indexes[i];
                    var header = headers[index];
                    var value = index < row.Count ? row[index] : null;
                    value = CsvFieldAccessPolicy.MaskValue(header, value, options.Roles);
                    value = CsvFormulaGuard.Sanitize(value, options.PreventFormulaInjection);
                    values[i] = value;
                }

                await writer.WriteLineAsync(CsvExporter.BuildRow(values)).ConfigureAwait(false);
                rowCount++;
                if (progress is not null && options.ProgressEveryRows > 0 && rowCount % options.ProgressEveryRows == 0)
                {
                    progress.Report(new CsvStreamExportProgress(rowCount, metadata.MatchedCount, null));
                }
            }

            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            bytes = destination.CanSeek ? destination.Position : 0;
        }

        progress?.Report(new CsvStreamExportProgress(rowCount, metadata.MatchedCount, 100));
        return new CsvStreamExportResult(rowCount, bytes, exportedHeaders, options.IncludeUtf8Bom);
    }
}

/// <summary>导出参数快照：记录发起人、角色、查询范围、筛选、配置版本与导出数据条数，可随文件落盘审计。</summary>
public sealed record ExportParameterSnapshot(
    string JobId,
    string UserName,
    IReadOnlyList<string> Roles,
    IReadOnlyDictionary<string, string?> Parameters,
    string? QueryRange,
    string? Filters,
    string? Sort,
    string? ConfigVersion,
    string? SoftwareVersion,
    DateTimeOffset RequestedAtUtc,
    long? MatchedCount,
    long? ExportedCount = null);

public enum CsvExportJobStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Cancelled = 3,
    Failed = 4
}

public sealed record CsvExportJobView(
    string JobId,
    CsvExportJobStatus Status,
    long ProcessedRows,
    long? TotalRows,
    double? Percent,
    string? OutputPath,
    long? ExportedRows,
    string? Error,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    ExportParameterSnapshot Snapshot);

public sealed class CsvExportJobRequest
{
    public string JobId { get; init; } = Guid.NewGuid().ToString("N");
    public required string FileNamePrefix { get; init; }
    public required string OutputDirectory { get; init; }
    public required IReadOnlyList<string> Headers { get; init; }
    public required Func<CancellationToken, IAsyncEnumerable<IReadOnlyList<string?>>> Rows { get; init; }
    public CsvExportMetadata Metadata { get; init; } = new();
    public CsvStreamExportOptions Options { get; init; } = new();
    public string UserName { get; init; } = "";
    public IReadOnlyList<string> Roles { get; init; } = [];
    public IReadOnlyDictionary<string, string?> Parameters { get; init; } = new Dictionary<string, string?>();
    public long? TotalRows { get; init; }
    public string? ConfigVersion { get; init; }
    public string? SoftwareVersion { get; init; }
}

/// <summary>
/// 后台 CSV 导出任务：Channel 排队、后台执行、进度查询、取消、参数快照与数据条数记录。
/// </summary>
public sealed class CsvExportJobService : IAsyncDisposable
{
    private sealed class JobState
    {
        public required CsvExportJobRequest Request { get; init; }
        public required ExportParameterSnapshot Snapshot { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }
        public TaskCompletionSource<CsvExportJobView> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CsvExportJobStatus Status { get; set; } = CsvExportJobStatus.Queued;
        public long ProcessedRows { get; set; }
        public long? TotalRows { get; init; }
        public double? Percent { get; set; }
        public string? OutputPath { get; set; }
        public long? ExportedRows { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? FinishedAtUtc { get; set; }
    }

    private readonly Channel<JobState> _queue = Channel.CreateUnbounded<JobState>();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private readonly Task _worker;
    private readonly CancellationTokenSource _shutdown = new();

    public CsvExportJobService()
    {
        _worker = Task.Run(ProcessQueueAsync);
    }

    public CsvExportJobView Start(CsvExportJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.JobId))
        {
            request = CloneWithId(request, Guid.NewGuid().ToString("N"));
        }
        var metadata = request.Metadata;
        var snapshot = new ExportParameterSnapshot(
            request.JobId,
            request.UserName,
            request.Roles.ToList(),
            new Dictionary<string, string?>(request.Parameters),
            metadata.QueryRange,
            metadata.Filters,
            metadata.Sort,
            request.ConfigVersion ?? metadata.ConfigVersion,
            request.SoftwareVersion ?? metadata.SoftwareVersion,
            DateTimeOffset.UtcNow,
            request.TotalRows ?? metadata.MatchedCount);
        var state = new JobState
        {
            Request = request,
            Snapshot = snapshot,
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token),
            TotalRows = request.TotalRows
        };
        if (!_jobs.TryAdd(request.JobId, state))
        {
            state.Cancellation.Dispose();
            throw new InvalidOperationException($"导出任务已存在：{request.JobId}");
        }
        if (!_queue.Writer.TryWrite(state))
        {
            Fail(state, "导出队列不可用。");
            return ToView(state);
        }
        return ToView(state);
    }

    public CsvExportJobView? Get(string jobId)
        => _jobs.TryGetValue(jobId, out var state) ? ToView(state) : null;

    public bool Cancel(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state)
            || state.Status is CsvExportJobStatus.Completed or CsvExportJobStatus.Cancelled or CsvExportJobStatus.Failed)
        {
            return false;
        }
        state.Cancellation.Cancel();
        return true;
    }

    public Task<CsvExportJobView> WaitAsync(string jobId)
        => _jobs.TryGetValue(jobId, out var state)
            ? state.Completion.Task
            : Task.FromException<CsvExportJobView>(new KeyNotFoundException($"导出任务不存在：{jobId}"));

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch
        {
            // 关闭期间忽略任务异常
        }
        foreach (var state in _jobs.Values)
        {
            state.Cancellation.Dispose();
        }
        _shutdown.Dispose();
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var state in _queue.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
        {
            if (state.Status == CsvExportJobStatus.Cancelled)
            {
                Complete(state);
                continue;
            }
            await RunJobAsync(state).ConfigureAwait(false);
        }
    }

    private async Task RunJobAsync(JobState state)
    {
        var request = state.Request;
        state.Status = CsvExportJobStatus.Running;
        state.StartedAtUtc = DateTimeOffset.UtcNow;
        var tempPath = Path.Combine(request.OutputDirectory, $".{request.JobId}.partial.csv");
        var finalPath = Path.Combine(request.OutputDirectory, $"{request.FileNamePrefix}_{request.JobId[..Math.Min(8, request.JobId.Length)]}.csv");
        try
        {
            Directory.CreateDirectory(request.OutputDirectory);
            var progress = new SyncProgress(update =>
            {
                state.ProcessedRows = update.ProcessedRows;
                state.Percent = state.TotalRows is { } total && total > 0
                    ? Math.Round(update.ProcessedRows * 100.0 / total, 1)
                    : update.Percent;
            });
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                var result = await CsvStreamExporter.WriteAsync(
                    stream,
                    request.Metadata,
                    request.Headers,
                    request.Rows(state.Cancellation.Token),
                    request.Options,
                    progress,
                    state.Cancellation.Token).ConfigureAwait(false);
                state.ExportedRows = result.ExportedRows;
                state.ProcessedRows = result.ExportedRows;
                state.Percent = 100;
            }

            File.Move(tempPath, finalPath, overwrite: true);
            state.OutputPath = finalPath;
            state.Status = CsvExportJobStatus.Completed;
            await WriteSnapshotAsync(finalPath + ".snapshot.json", state).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            state.Status = CsvExportJobStatus.Cancelled;
            state.Error = "导出已取消。";
            await WriteSnapshotAsync(finalPath + ".snapshot.json", state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            state.Status = CsvExportJobStatus.Failed;
            state.Error = McpLikeErrorSanitizer(ex.Message);
            await WriteSnapshotAsync(finalPath + ".snapshot.json", state).ConfigureAwait(false);
        }
        finally
        {
            state.FinishedAtUtc = DateTimeOffset.UtcNow;
            Complete(state);
        }
    }

    private async Task WriteSnapshotAsync(string path, JobState state)
    {
        try
        {
            var snapshot = state.Snapshot with { ExportedCount = state.ExportedRows };
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            await File.WriteAllTextAsync(path, json).ConfigureAwait(false);
        }
        catch
        {
            // 快照写入失败不改变导出结果
        }
    }

    private static void Fail(JobState state, string error)
    {
        state.Status = CsvExportJobStatus.Failed;
        state.Error = error;
        state.FinishedAtUtc = DateTimeOffset.UtcNow;
        Complete(state);
    }

    private static void Complete(JobState state)
        => state.Completion.TrySetResult(ToView(state));

    private static CsvExportJobView ToView(JobState state)
        => new(
            state.Request.JobId,
            state.Status,
            state.ProcessedRows,
            state.TotalRows,
            state.Percent,
            state.OutputPath,
            state.ExportedRows,
            state.Error,
            state.CreatedAtUtc,
            state.StartedAtUtc,
            state.FinishedAtUtc,
            state.Snapshot with { ExportedCount = state.ExportedRows });

    private static CsvExportJobRequest CloneWithId(CsvExportJobRequest request, string id)
        => new()
        {
            JobId = id,
            FileNamePrefix = request.FileNamePrefix,
            OutputDirectory = request.OutputDirectory,
            Headers = request.Headers,
            Rows = request.Rows,
            Metadata = request.Metadata,
            Options = request.Options,
            UserName = request.UserName,
            Roles = request.Roles,
            Parameters = request.Parameters,
            TotalRows = request.TotalRows,
            ConfigVersion = request.ConfigVersion,
            SoftwareVersion = request.SoftwareVersion
        };

    private static string McpLikeErrorSanitizer(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "导出失败。";
        }
        var line = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "导出失败。";
        return line.Length > 200 ? line[..200] : line;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理尽力而为
        }
    }

    private sealed class SyncProgress(Action<CsvStreamExportProgress> update) : IProgress<CsvStreamExportProgress>
    {
        public void Report(CsvStreamExportProgress value) => update(value);
    }
}
