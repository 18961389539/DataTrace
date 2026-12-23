using System.Globalization;
using System.Text.Json;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;

namespace DataTrace.Collector;

/// <summary>配置期字段的推断类型（按样例值的字面形态归类，不是采集落库类型）。</summary>
public enum FileFieldKind
{
    Number = 0,
    String = 1,
    Boolean = 2,
    Null = 3,
    Object = 4,
    Array = 5
}

/// <summary>
/// 解析出的单个字段（JSON 叶子或 CSV 一列）。
/// </summary>
/// <param name="Path">字段路径（JSON 普通字段是旧版 <c>a.b.c</c>，含特殊字符、数组或歧义时为 JSON Pointer，如 <c>/Pressure.Value</c>；CSV 是列名）。</param>
/// <param name="Sample">样例值预览（超长会截断）。</param>
/// <param name="Kind">按样例值字面形态推断的类型。</param>
/// <param name="IsNumeric">样例值能否按采集口径读成数字（含数字串；带前导零的长数字串不算，避免丢零）。</param>
/// <param name="IsEmpty">样例值为空（null 或空白）。</param>
/// <param name="Selectable">能否点「选择」当作点位字段。</param>
/// <param name="Note">诊断备注（数组不支持下标、列名重复、超层级等）。</param>
public sealed record FileFieldInfo(
    string Path,
    string Sample,
    FileFieldKind Kind,
    bool IsNumeric,
    bool IsEmpty,
    bool Selectable,
    string? Note)
{
    /// <summary>「推断类型」列的显示文本。</summary>
    public string KindText => Kind switch
    {
        FileFieldKind.Number => "数值",
        FileFieldKind.String => "文本",
        FileFieldKind.Boolean => "布尔",
        FileFieldKind.Null => "空值",
        FileFieldKind.Object => "对象",
        _ => "数组"
    };
}

/// <summary>
/// 数据文件的配置期解析结果。全程只读：不移动、不删除、不归档正式生产文件。
/// </summary>
/// <param name="FileExists">文件是否存在。</param>
/// <param name="Path">被解析的路径。</param>
/// <param name="LastWriteTime">文件最后修改时间（本地时间）。</param>
/// <param name="FileSize">实际读取的字节数。</param>
/// <param name="Encoding">识别出的编码：utf-8 / utf-8-bom / utf-16le / utf-16be / unknown。</param>
/// <param name="Ok">是否解析成功。</param>
/// <param name="Error">失败原因。</param>
/// <param name="Fields">字段清单。</param>
/// <param name="DuplicateColumns">CSV 重复列名（采集路径会拒绝这种文件）。</param>
/// <param name="Truncated">字段过多被截断（只展示前若干条）。</param>
public sealed record FileSchemaProbeResult(
    bool FileExists,
    string Path,
    DateTime? LastWriteTime,
    long FileSize,
    string Encoding,
    bool Ok,
    string? Error,
    IReadOnlyList<FileFieldInfo> Fields,
    IReadOnlyList<string> DuplicateColumns,
    bool Truncated)
{
    /// <summary>JSON 中重复出现的字段路径（无法确定对应哪一个值，相关字段均不可选）。</summary>
    public IReadOnlyList<string> DuplicatePaths { get; init; } = [];

    /// <summary>JSON 中重复出现的属性名（含嵌套对象与数组元素内的重复，相关字段均不可选）。</summary>
    public IReadOnlyList<string> DuplicateProperties { get; init; } = [];

    /// <summary>失败类型（成功或解析格式错误时为 <see cref="FileSchemaProbeFailureKind.None"/>）。</summary>
    public FileSchemaProbeFailureKind FailureKind { get; init; } = FileSchemaProbeFailureKind.None;
}

/// <summary>字段选择后用正式采集解析器复核的结果。</summary>
/// <param name="Ok">正式解析器能否按当前字段路径与数据类型取到值。</param>
/// <param name="FieldPath">被复核的字段路径。</param>
/// <param name="Error">复核失败原因；成功时为 null。</param>
public sealed record FileFieldSelectionVerification(bool Ok, string FieldPath, string? Error);

/// <summary>配置期文件解析失败类型，供界面区分超时、取消、文件正在写入等情况。</summary>
public enum FileSchemaProbeFailureKind
{
    None = 0,
    InvalidPath = 1,
    NotFound = 2,
    TooLarge = 3,
    IoError = 4,
    Timeout = 5,
    Canceled = 6,
    FileChanging = 7
}

/// <summary>
/// 配置期数据文件解析器：列出 JSON 字段路径 / CSV 列名、样例值与推断类型，供弹窗一键选字段。
/// </summary>
/// <remarks>
/// 与采集共用 <see cref="FileSourceContentParser"/> / <see cref="JsonFieldReader"/> / <see cref="CsvFieldReader"/>
/// 的口径，避免"配置期能选、采集却取不到"。打开文件只读共享（<see cref="FileShare.ReadWrite"/>），
/// <b>不移动、不删除、不归档</b>正式生产文件，也不写回任何内容。
/// </remarks>
public static class FileSchemaProbe
{
    /// <summary>字段行数上限，防止超大 JSON 把界面表格撑爆。</summary>
    public const int MaxFields = 300;

    /// <summary>样例值展示长度上限（字符）。</summary>
    public const int MaxSampleLength = 64;

    /// <summary>默认解析超时时间（秒）：网络共享目录/离线设备卡住时不让界面无限等待。</summary>
    public const int DefaultTimeoutSeconds = 10;

    /// <summary>默认解析超时时间。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// 异步读文件并解析。文件不存在 / 过大 / 编码不识别 / 超时 / 取消 / 正在写入都会返回带原因的失败结果。
    /// </summary>
    /// <remarks>
    /// 整个读取与元数据检查都放到独立后台线程执行，并通过 <paramref name="timeout"/>（默认 10 秒）与
    /// <paramref name="cancellationToken"/> 控制等待上限：即使网络共享目录的同步打开调用卡住，
    /// 界面也能在超时或取消后立即恢复，不会阻塞其他操作。读取循环逐块累计字节数，文件在读取中增长
    /// 超过 <paramref name="maxBytes"/> 会立即停止；读取前后还会比对文件大小与修改时间，变化则提示正在写入。
    /// </remarks>
    public static Task<FileSchemaProbeResult> ProbeFileAsync(
        string? path,
        DataFileFormat format,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        long? maxBytes = null)
        => ProbeFileWithHooksAsync(path, format, cancellationToken, timeout, maxBytes, null, null);

    /// <summary>测试专用：在读取刚取得初始长度后、读完字节后插入观察点，用于确定性验证写入中/增长上限。</summary>
    internal static Task<FileSchemaProbeResult> ProbeFileWithTestHooksAsync(
        string? path,
        DataFileFormat format,
        Func<CancellationToken, Task>? afterInitialLength = null,
        Func<CancellationToken, Task>? afterRead = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        long? maxBytes = null)
        => ProbeFileWithHooksAsync(path, format, cancellationToken, timeout, maxBytes, afterInitialLength, afterRead);

    private static async Task<FileSchemaProbeResult> ProbeFileWithHooksAsync(
        string? path,
        DataFileFormat format,
        CancellationToken cancellationToken,
        TimeSpan? timeout,
        long? maxBytes,
        Func<CancellationToken, Task>? afterInitialLength,
        Func<CancellationToken, Task>? afterRead)
    {
        var target = (path ?? "").Trim();
        if (target.Length == 0)
        {
            return ProbeFailure(
                target,
                FileSchemaProbeFailureKind.InvalidPath,
                false,
                "没有配置数据文件路径");
        }

        var timeoutValue = timeout ?? DefaultTimeout;
        var limit = maxBytes is > 0 ? maxBytes.Value : FileSourceReader.MaxInputBytes;
        if (cancellationToken.IsCancellationRequested)
        {
            return CanceledProbe(target);
        }

        if (timeoutValue <= TimeSpan.Zero)
        {
            return TimedOutProbe(target, timeoutValue);
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutValue);
        var work = Task.Factory.StartNew(
            () => ProbeFileCoreAsync(
                target,
                format,
                limit,
                timeoutCts.Token,
                afterInitialLength,
                afterRead),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        try
        {
            return await work.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? CanceledProbe(target)
                : TimedOutProbe(target, timeoutValue);
        }
        catch (Exception ex)
        {
            return ProbeFailure(
                target,
                FileSchemaProbeFailureKind.IoError,
                false,
                $"数据文件读取失败：{ex.Message}");
        }
        finally
        {
            DisposeWhenDone(work, timeoutCts);
        }
    }

    /// <summary>同步包装（仅兼容旧调用与测试；界面必须使用 <see cref="ProbeFileAsync"/>）。</summary>
    public static FileSchemaProbeResult ProbeFile(string? path, DataFileFormat format)
        => ProbeFileAsync(path, format).GetAwaiter().GetResult();

    private static async Task<FileSchemaProbeResult> ProbeFileCoreAsync(
        string target,
        DataFileFormat format,
        long maxBytes,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? afterInitialLength,
        Func<CancellationToken, Task>? afterRead)
    {
        var read = await ReadFileBytesAsync(
                target,
                maxBytes,
                cancellationToken,
                afterInitialLength,
                afterRead)
            .ConfigureAwait(false);
        if (!read.Ok)
        {
            return new FileSchemaProbeResult(
                read.FileExists,
                target,
                read.LastWriteTime,
                read.FileSize,
                "unknown",
                false,
                read.Error,
                [],
                [],
                false)
            {
                FailureKind = read.FailureKind
            };
        }

        return ProbeBytes(read.Bytes, format, target, read.LastWriteTime, read.FileSize);
    }

    private sealed record FileReadOutcome(
        bool Ok,
        FileSchemaProbeFailureKind FailureKind,
        string Path,
        byte[] Bytes,
        DateTime? LastWriteTime,
        long FileSize,
        bool FileExists,
        string? Error)
    {
        public static FileReadOutcome Success(string path, byte[] bytes, DateTime? lastWriteTime, long fileSize)
            => new(true, FileSchemaProbeFailureKind.None, path, bytes, lastWriteTime, fileSize, true, null);

        public static FileReadOutcome Fail(
            FileSchemaProbeFailureKind kind,
            string path,
            bool fileExists,
            DateTime? lastWriteTime,
            long fileSize,
            string error)
            => new(false, kind, path, [], lastWriteTime, fileSize, fileExists, error);
    }

    /// <summary>
    /// 在后台线程异步读取整个文件：逐块限制字节数、响应取消、读取前后核对大小与修改时间。
    /// </summary>
    private static async Task<FileReadOutcome> ReadFileBytesAsync(
        string target,
        long maxBytes,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? afterInitialLength,
        Func<CancellationToken, Task>? afterRead)
    {
        cancellationToken.ThrowIfCancellationRequested();

        FileInfo info;
        try
        {
            info = new FileInfo(target);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return FileReadOutcome.Fail(
                FileSchemaProbeFailureKind.InvalidPath,
                target,
                false,
                null,
                0,
                $"数据文件路径无效：{ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();

        FileStream stream;
        try
        {
            // 只读 + 允许设备同时覆写/删改：解析预览绝不占用生产文件，更不归档。
            stream = new FileStream(
                target,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return FileReadOutcome.Fail(
                FileSchemaProbeFailureKind.InvalidPath,
                target,
                false,
                null,
                0,
                $"数据文件路径无效：{ex.Message}");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileReadOutcome.Fail(
                FileSchemaProbeFailureKind.NotFound,
                target,
                false,
                null,
                0,
                $"数据文件不存在：{target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileReadOutcome.Fail(
                FileSchemaProbeFailureKind.IoError,
                target,
                true,
                null,
                0,
                $"数据文件读取失败：{ex.Message}");
        }

        await using (stream.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            DateTime lastWriteUtcBefore;
            DateTime? lastWriteLocal;
            long lengthBefore;
            try
            {
                info.Refresh();
                lastWriteUtcBefore = info.LastWriteTimeUtc;
                lastWriteLocal = info.LastWriteTime;
                lengthBefore = stream.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return FileReadOutcome.Fail(
                    FileSchemaProbeFailureKind.IoError,
                    target,
                    true,
                    null,
                    0,
                    $"数据文件读取失败：{ex.Message}");
            }

            if (lengthBefore > maxBytes)
            {
                return FileReadOutcome.Fail(
                    FileSchemaProbeFailureKind.TooLarge,
                    target,
                    true,
                    lastWriteLocal,
                    lengthBefore,
                    $"数据文件超过 {FormatByteLimit(maxBytes)} 上限，请用小样例文件解析");
            }

            if (afterInitialLength is not null)
            {
                await afterInitialLength(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var capacity = (int)Math.Min(lengthBefore, int.MaxValue);
            using var buffer = new MemoryStream(capacity);
            var chunk = new byte[81920];
            long total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 每次最多读到“剩余上限 + 1”字节：文件在读取中持续增长也能立即发现并停读。
                var remaining = maxBytes - total;
                var toRead = (int)Math.Min(chunk.Length, remaining + 1);
                int read;
                try
                {
                    read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return FileReadOutcome.Fail(
                        FileSchemaProbeFailureKind.IoError,
                        target,
                        true,
                        lastWriteLocal,
                        total,
                        $"数据文件读取失败：{ex.Message}");
                }

                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    return FileReadOutcome.Fail(
                        FileSchemaProbeFailureKind.TooLarge,
                        target,
                        true,
                        lastWriteLocal,
                        total,
                        $"数据文件在读取过程中持续增长，已超过 {FormatByteLimit(maxBytes)} 上限并停止读取，请等待文件写完后再解析");
                }

                buffer.Write(chunk, 0, read);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (afterRead is not null)
            {
                await afterRead(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            DateTime? finalLastWrite;
            long finalSize;
            bool changed;
            try
            {
                info.Refresh();
                var lengthAfter = stream.Length;
                finalLastWrite = info.LastWriteTime;
                finalSize = Math.Max(total, lengthAfter);
                changed = !info.Exists
                          || lengthAfter != lengthBefore
                          || info.Length != lengthBefore
                          || total != lengthBefore
                          || info.LastWriteTimeUtc != lastWriteUtcBefore;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return FileReadOutcome.Fail(
                    FileSchemaProbeFailureKind.IoError,
                    target,
                    true,
                    lastWriteLocal,
                    total,
                    $"数据文件读取失败：{ex.Message}");
            }

            if (changed)
            {
                return FileReadOutcome.Fail(
                    FileSchemaProbeFailureKind.FileChanging,
                    target,
                    true,
                    finalLastWrite,
                    finalSize,
                    "数据文件正在写入或读取期间发生变化（大小或修改时间已改变），请等待设备写完后再解析");
            }

            return FileReadOutcome.Success(target, buffer.ToArray(), lastWriteLocal, total);
        }
    }

    private static FileSchemaProbeResult ProbeFailure(
        string path,
        FileSchemaProbeFailureKind kind,
        bool fileExists,
        string error,
        DateTime? lastWriteTime = null,
        long fileSize = 0)
        => new(
            fileExists,
            path,
            lastWriteTime,
            fileSize,
            "unknown",
            false,
            error,
            [],
            [],
            false)
        {
            FailureKind = kind
        };

    private static FileSchemaProbeResult CanceledProbe(string target)
        => ProbeFailure(target, FileSchemaProbeFailureKind.Canceled, false, "已取消文件解析");

    private static FileSchemaProbeResult TimedOutProbe(string target, TimeSpan timeout)
        => ProbeFailure(
            target,
            FileSchemaProbeFailureKind.Timeout,
            false,
            $"解析超时（超过 {FormatTimeout(timeout)}），请检查网络共享目录或文件状态后重试");

    private static string FormatTimeout(TimeSpan timeout)
    {
        if (timeout.TotalMilliseconds <= 0)
        {
            return "0 毫秒";
        }

        return timeout.TotalSeconds >= 1
            ? $"{timeout.TotalSeconds:0.#} 秒"
            : $"{Math.Ceiling(timeout.TotalMilliseconds):0} 毫秒";
    }

    private static string FormatByteLimit(long maxBytes)
    {
        const long Mb = 1024 * 1024;
        const long Kb = 1024;
        if (maxBytes >= Mb && maxBytes % Mb == 0)
        {
            return $"{maxBytes / Mb} MB";
        }

        if (maxBytes >= Kb && maxBytes % Kb == 0)
        {
            return $"{maxBytes / Kb} KB";
        }

        return $"{maxBytes} 字节";
    }

    /// <summary>超时/取消先返回界面后，后台任务可能仍在退出中：等它真正结束再释放超时 CTS。</summary>
    private static void DisposeWhenDone(Task work, CancellationTokenSource timeoutCts)
    {
        if (work.IsCompleted)
        {
            timeoutCts.Dispose();
            return;
        }

        _ = work.ContinueWith(
            _ => timeoutCts.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>解析内存里的文件内容（测试与已读到字节的场景）。</summary>
    public static FileSchemaProbeResult ProbeBytes(
        byte[] bytes,
        DataFileFormat format,
        string path = "",
        DateTime? lastWriteTime = null,
        long fileSize = -1)
    {
        var size = fileSize >= 0 ? fileSize : bytes.LongLength;
        if (bytes.Length == 0)
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, "unknown", false,
                "数据文件是空的", [], [], false);
        }

        var encoding = FileSourceContentParser.DetectEncoding(bytes);
        return format == DataFileFormat.Csv
            ? ProbeCsv(bytes, encoding, path, lastWriteTime, size)
            : ProbeJson(bytes, encoding, path, lastWriteTime, size);
    }

    private static FileSchemaProbeResult ProbeCsv(
        byte[] bytes,
        string encoding,
        string path,
        DateTime? lastWriteTime,
        long size)
    {
        // 与 FileSourceContentParser.ParseCsv 同一口径：CSV 只认 UTF-8（可带 BOM）。
        if (encoding is not ("utf-8" or "utf-8-bom"))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                "不是 UTF-8 文本（请把 CSV 另存为 UTF-8）", [], [], false);
        }

        if (!CsvFieldReader.TryListHeaders(bytes, out var headers, out var sampleRow, out var error))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                $"不是合法 CSV：{error}", [], [], false);
        }

        // 重复列名按采集口径会拒绝整个文件，这里只诊断不放行。
        var duplicates = headers
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        var fields = new List<FileFieldInfo>();
        var truncated = false;
        for (var i = 0; i < headers.Count; i++)
        {
            if (fields.Count >= MaxFields)
            {
                truncated = true;
                break;
            }

            var name = headers[i];
            var cell = i < sampleRow.Count ? sampleRow[i] : "";
            var kind = ClassifyCell(cell, out var isNumeric);
            var isEmpty = string.IsNullOrWhiteSpace(cell);
            var isDuplicate = duplicates.Contains(name, StringComparer.Ordinal);

            string? note = null;
            if (isDuplicate)
            {
                note = "表头列名重复，采集会拒绝整个文件";
            }
            else if (name.Length == 0)
            {
                note = "表头列名为空";
            }
            else if (HasLeadingZeroLoss(cell))
            {
                note = "有前导零，按数值采集会丢零（需保留请用文本类型）";
            }
            else if (isEmpty)
            {
                note = "样例值为空，无法推断类型";
            }

            var nameError = CsvColumnRules.Error(name);
            var selectable = !isDuplicate && name.Length > 0 && nameError is null;
            if (selectable is false && note is null && nameError is not null)
            {
                note = nameError;
            }

            fields.Add(new FileFieldInfo(
                name,
                Truncate(cell),
                kind,
                isNumeric,
                isEmpty,
                selectable,
                note));
        }

        return new FileSchemaProbeResult(
            true, path, lastWriteTime, size, encoding, true,
            null, fields, duplicates, truncated);
    }

    /// <summary>
    /// 字段选择后异步用正式采集解析器（<see cref="FileSourceContentParser"/>）复核：
    /// 按当前字段路径与数据类型重新读取数据文件，确认正式链路确实能取到值。
    /// 与 <see cref="ProbeFileAsync"/> 共用后台读取、超时、取消、字节上限与写入中检测。
    /// </summary>
    public static async Task<FileFieldSelectionVerification> VerifySelectionAsync(
        string? path,
        DataFileFormat format,
        string? fieldPath,
        PlcDataType dataType,
        string? eventField = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        var field = (fieldPath ?? "").Trim();
        if (field.Length == 0)
        {
            return new FileFieldSelectionVerification(false, "", "JSON 字段不能为空");
        }

        var target = (path ?? "").Trim();
        if (target.Length == 0)
        {
            return new FileFieldSelectionVerification(false, field, "没有配置数据文件路径");
        }

        var timeoutValue = timeout ?? DefaultTimeout;
        if (cancellationToken.IsCancellationRequested)
        {
            return new FileFieldSelectionVerification(false, field, "已取消字段复核");
        }

        if (timeoutValue <= TimeSpan.Zero)
        {
            return new FileFieldSelectionVerification(
                false,
                field,
                $"字段复核超时（超过 {FormatTimeout(timeoutValue)}），请检查网络共享或文件状态后重试");
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutValue);
        var work = Task.Factory.StartNew(
            () => VerifySelectionCoreAsync(target, format, field, dataType, eventField, timeoutCts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        try
        {
            return await work.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new FileFieldSelectionVerification(
                false,
                field,
                cancellationToken.IsCancellationRequested
                    ? "已取消字段复核"
                    : $"字段复核超时（超过 {FormatTimeout(timeoutValue)}），请检查网络共享或文件状态后重试");
        }
        catch (Exception ex)
        {
            return new FileFieldSelectionVerification(false, field, $"正式采集解析器复核异常：{ex.Message}");
        }
        finally
        {
            DisposeWhenDone(work, timeoutCts);
        }
    }

    /// <summary>同步包装（仅兼容旧调用与测试；界面必须使用 <see cref="VerifySelectionAsync"/>）。</summary>
    public static FileFieldSelectionVerification VerifySelection(
        string? path,
        DataFileFormat format,
        string? fieldPath,
        PlcDataType dataType,
        string? eventField = null)
        => VerifySelectionAsync(path, format, fieldPath, dataType, eventField).GetAwaiter().GetResult();

    private static async Task<FileFieldSelectionVerification> VerifySelectionCoreAsync(
        string target,
        DataFileFormat format,
        string field,
        PlcDataType dataType,
        string? eventField,
        CancellationToken cancellationToken)
    {
        var read = await ReadFileBytesAsync(
                target,
                FileSourceReader.MaxInputBytes,
                cancellationToken,
                afterInitialLength: null,
                afterRead: null)
            .ConfigureAwait(false);
        if (!read.Ok)
        {
            return new FileFieldSelectionVerification(false, field, read.Error ?? "数据文件读取失败");
        }

        var tag = new TagDefinition
        {
            Id = 1,
            Name = "字段复核",
            Address = field,
            DataType = dataType,
            Source = TagDataSource.JsonFile,
            Enabled = true
        };
        var station = new Station
        {
            Id = 0,
            Code = "FIELD-VERIFY",
            DataFilePath = target,
            DataFileFormat = format,
            DataFileEventField = (eventField ?? "").Trim(),
            Tags = [tag]
        };

        try
        {
            var outcome = FileSourceContentParser.Parse(station, read.Bytes);
            if (outcome.Status != FileSourceReadStatus.Ok)
            {
                return new FileFieldSelectionVerification(
                    false,
                    field,
                    outcome.Error ?? $"正式采集解析失败（{outcome.Status}）");
            }

            if (!outcome.Values.ContainsKey(tag.Id))
            {
                var missing = outcome.MissingFields.FirstOrDefault();
                var message = missing.Field is { Length: > 0 } missingField
                    ? $"数据文件里缺少字段「{missingField}」"
                    : "数据文件里没有该字段，或字段值为空";
                return new FileFieldSelectionVerification(false, field, message);
            }

            return new FileFieldSelectionVerification(true, field, null);
        }
        catch (Exception ex)
        {
            return new FileFieldSelectionVerification(false, field, $"正式采集解析器复核异常：{ex.Message}");
        }
    }

    private static FileSchemaProbeResult ProbeJson(
        byte[] bytes,
        string encoding,
        string path,
        DateTime? lastWriteTime,
        long size)
    {
        if (!FileSourceContentParser.TryDecodeText(bytes, encoding, out var text))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                "数据文件编码无法识别（仅支持 UTF-8 / UTF-16）", [], [], false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                $"不是合法 JSON：{ex.Message}", [], [], false);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new FileSchemaProbeResult(
                    true, path, lastWriteTime, size, encoding, false,
                    "JSON 根节点必须是对象（数组/标量根没有可按路径取值的字段）", [], [], false);
            }

            var rawFields = new List<ProbedJsonField>();
            var rawDuplicateProperties = new List<DuplicateJsonProperty>();
            var truncated = !WalkJson(root, [], hasArray: false, depth: 0, rawFields, rawDuplicateProperties);

            var duplicatePathSet = rawFields
                .GroupBy(field => field.Info.Path, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.Ordinal);
            var duplicateProperties = rawDuplicateProperties
                .GroupBy(item => item.Path, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            var duplicatePaths = rawFields
                .Select(field => field.Info.Path)
                .Where(duplicatePathSet.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var fields = new List<FileFieldInfo>(rawFields.Count);
            foreach (var raw in rawFields)
            {
                var notes = new List<string>(2);
                var duplicateProperty = duplicateProperties.FirstOrDefault(
                    item => IsTokenPrefix(item.Tokens, raw.Tokens));
                if (duplicateProperty is not null)
                {
                    notes.Add($"位于重复 JSON 属性名「{duplicateProperty.Name}」下，取值存在歧义");
                }

                if (duplicatePathSet.Contains(raw.Info.Path))
                {
                    notes.Add("字段路径重复，无法确定对应哪一个值");
                }

                var info = raw.Info;
                if (notes.Count > 0)
                {
                    var duplicateNote = string.Join("；", notes);
                    info = info with
                    {
                        Selectable = false,
                        Note = info.Note is null ? duplicateNote : $"{duplicateNote}；{info.Note}"
                    };
                }

                fields.Add(info);
            }

            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, true,
                null, fields, [], truncated)
            {
                DuplicatePaths = duplicatePaths,
                DuplicateProperties = duplicateProperties.Select(item => item.Path).ToList()
            };
        }
    }

    private sealed record ProbedJsonField(FileFieldInfo Info, string[] Tokens);

    private sealed record DuplicateJsonProperty(string Name, string Path, string[] Tokens);

    /// <summary>递归展开 JSON（含数组下标）。返回 false 表示字段行数已达上限（截断）。</summary>
    private static bool WalkJson(
        JsonElement element,
        List<string> tokens,
        bool hasArray,
        int depth,
        List<ProbedJsonField> fields,
        List<DuplicateJsonProperty> duplicateProperties)
    {
        if (fields.Count >= MaxFields)
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var hasChild = false;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    hasChild = true;
                    if (!seen.Add(property.Name))
                    {
                        tokens.Add(property.Name);
                        duplicateProperties.Add(new DuplicateJsonProperty(
                            property.Name,
                            BuildProbePath(tokens, hasArray),
                            tokens.ToArray()));
                        tokens.RemoveAt(tokens.Count - 1);
                    }

                    tokens.Add(property.Name);
                    var walked = WalkJson(
                        property.Value,
                        tokens,
                        hasArray,
                        depth + 1,
                        fields,
                        duplicateProperties);
                    tokens.RemoveAt(tokens.Count - 1);
                    if (!walked)
                    {
                        return false;
                    }
                }

                if (!hasChild)
                {
                    fields.Add(new ProbedJsonField(
                        new FileFieldInfo(
                            BuildProbePath(tokens, hasArray),
                            "{}",
                            FileFieldKind.Object,
                            false,
                            false,
                            false,
                            "空对象，取不到值"),
                        tokens.ToArray()));
                }

                return true;

            case JsonValueKind.Array:
                var count = element.GetArrayLength();
                var arrayPointer = BuildProbePath(tokens, forcePointer: true);
                var pointerExample = JsonFieldRules.BuildPointer(tokens.Append("0"));
                fields.Add(new ProbedJsonField(
                    new FileFieldInfo(
                        arrayPointer,
                        $"[{count} 项]",
                        FileFieldKind.Array,
                        false,
                        false,
                        false,
                        count == 0
                            ? "空数组，取不到值"
                            : $"数组共 {count} 项，请选择具体下标字段（JSON Pointer 如 {pointerExample}）"),
                    tokens.ToArray()));
                if (count == 0)
                {
                    return true;
                }

                for (var i = 0; i < count; i++)
                {
                    if (fields.Count >= MaxFields)
                    {
                        return false;
                    }

                    tokens.Add(i.ToString(CultureInfo.InvariantCulture));
                    var walked = WalkJson(
                        element[i],
                        tokens,
                        hasArray: true,
                        depth + 1,
                        fields,
                        duplicateProperties);
                    tokens.RemoveAt(tokens.Count - 1);
                    if (!walked)
                    {
                        return false;
                    }
                }

                return true;

            default:
                fields.Add(new ProbedJsonField(
                    MakeLeaf(BuildProbePath(tokens, hasArray), element, depth),
                    tokens.ToArray()));
                return true;
        }
    }

    /// <summary>
    /// 探针优先沿用旧版点路径（老配置与简洁字段保持原样）；含特殊字符、空白、点/斜杠/波浪号、
    /// 数组下标时自动改用标准 JSON Pointer，确保选出的路径与正式解析器一一对应。
    /// </summary>
    private static string BuildProbePath(IReadOnlyList<string> tokens, bool forcePointer)
    {
        if (tokens.Count == 0)
        {
            return "";
        }

        if (forcePointer || tokens.Any(token => !IsLegacySafeSegment(token)))
        {
            return JsonFieldRules.BuildPointer(tokens);
        }

        return string.Join('.', tokens);
    }

    private static bool IsLegacySafeSegment(string segment)
    {
        if (segment.Length == 0)
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (c == '.' || c == '/' || c == '~' || c == '[' || c == ']' || char.IsWhiteSpace(c))
            {
                return false;
            }

            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTokenPrefix(IReadOnlyList<string> prefix, IReadOnlyList<string> tokens)
    {
        if (prefix.Count == 0 || prefix.Count > tokens.Count)
        {
            return false;
        }

        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(prefix[i], tokens[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static FileFieldInfo MakeLeaf(string path, JsonElement element, int depth)
    {
        var kind = element.ValueKind switch
        {
            JsonValueKind.Number => FileFieldKind.Number,
            JsonValueKind.String => FileFieldKind.String,
            JsonValueKind.True or JsonValueKind.False => FileFieldKind.Boolean,
            _ => FileFieldKind.Null
        };

        var sample = element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "null"
        };

        var isEmpty = kind == FileFieldKind.Null
                      || (kind == FileFieldKind.String && string.IsNullOrWhiteSpace(sample));

        // JSON 本身有类型：字符串一律按文本推断（"00123" 这类条码不能被误判成数字），
        // 但数字串仍标记 IsNumeric，供"数字与文本类型匹配"提示与手动改类型时参考。
        var isNumeric = kind == FileFieldKind.Number
                        || (kind == FileFieldKind.String && !HasLeadingZeroLoss(sample)
                            && double.TryParse(sample.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));

        string? note;
        var overDepth = depth > JsonFieldRules.MaxDepth;
        if (overDepth)
        {
            note = $"字段路径超过 {JsonFieldRules.MaxDepth} 层上限，采集取不到";
        }
        else if (kind == FileFieldKind.Null)
        {
            note = "样例值为空，无法推断类型";
        }
        else if (isEmpty)
        {
            note = "样例值为空，无法推断类型";
        }
        else if (kind == FileFieldKind.Boolean)
        {
            note = "布尔值按文本采集（true / false）";
        }
        else if (isNumeric && kind == FileFieldKind.String)
        {
            note = "内容是数字，可按数值采集";
        }
        else if (HasLeadingZeroLoss(sample))
        {
            note = "有前导零，按数值采集会丢零（需保留请用文本类型）";
        }
        else
        {
            note = null;
        }

        return new FileFieldInfo(
            path,
            Truncate(sample),
            kind,
            isNumeric,
            isEmpty,
            Selectable: !overDepth,
            Note: note);
    }

    /// <summary>CSV 单元格类型推断：数字 → 数值，空 → 空值，其余 → 文本。</summary>
    private static FileFieldKind ClassifyCell(string cell, out bool isNumeric)
    {
        if (string.IsNullOrWhiteSpace(cell))
        {
            isNumeric = false;
            return FileFieldKind.Null;
        }

        var text = cell.Trim();
        if (HasLeadingZeroLoss(text))
        {
            isNumeric = false;
            return FileFieldKind.String;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            isNumeric = true;
            return FileFieldKind.Number;
        }

        isNumeric = false;
        return FileFieldKind.String;
    }

    /// <summary>
    /// 像 <c>00123</c> 这样带前导零的数字串：按数值采集会静默丢零（变成 123），
    /// 条码/工号类字段尤其危险，所以推断成文本并提示。
    /// </summary>
    private static bool HasLeadingZeroLoss(string text)
    {
        var value = text.Trim();
        if (value.Length < 2)
        {
            return false;
        }

        var start = value[0] is '+' or '-' ? 1 : 0;
        return start + 1 < value.Length
               && value[start] == '0'
               && (char.IsDigit(value[start + 1]) || value[start + 1] == '.');
    }

    private static string Truncate(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var singleLine = value.Replace("\r", "\\r").Replace("\n", "\\n");
        return singleLine.Length <= MaxSampleLength
            ? singleLine
            : singleLine[..MaxSampleLength] + "…";
    }
}
