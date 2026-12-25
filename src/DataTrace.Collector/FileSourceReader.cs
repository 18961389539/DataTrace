using System.Collections.Concurrent;
using System.Security.Cryptography;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>一次文件读取的产物：归档引用 + 来源元数据 + 各文件源点位取到的值。</summary>
public sealed record FileSourceRead(
    IReadOnlyDictionary<int, SourceTagValue> Values,
    string ArchivePath,
    long ArchiveSize,
    uint ArchiveCrc,
    short ErrorCode = 0,
    string? Error = null,
    FileSourceReadStatus Status = FileSourceReadStatus.Ok,
    string? SourceFormat = null,
    string? SourceEncoding = null,
    string? OriginalFileName = null,
    string? Sha256 = null,
    string? EventIdentity = null,
    string? FileIdentity = null)
{
    public static FileSourceRead Failure(short errorCode, string error)
        => new(new Dictionary<int, SourceTagValue>(), "", 0, 0, errorCode, error, FileSourceReadStatus.Failed);

    public static FileSourceRead Failure(
        FileSourceReadStatus status,
        short errorCode,
        string error,
        string? archivePath = null,
        long archiveSize = 0,
        uint archiveCrc = 0,
        string? sourceFormat = null,
        string? sourceEncoding = null,
        string? originalFileName = null,
        string? sha256 = null,
        string? eventIdentity = null,
        string? fileIdentity = null)
        => new(
            new Dictionary<int, SourceTagValue>(),
            archivePath ?? "",
            archiveSize,
            archiveCrc,
            errorCode,
            error,
            status,
            sourceFormat,
            sourceEncoding,
            originalFileName,
            sha256,
            eventIdentity,
            fileIdentity);
}

public sealed record SourceTagValue(double? Numeric, string? Text);

public sealed class FileSourceReader
{
    public const long MaxInputBytes = 16L * 1024 * 1024;
    public const int MaxIdentityHistory = 1024;

    private sealed class ConsumptionState
    {
        public readonly object Gate = new();
        public string? LastFingerprint;
        public string? LastSha256;
        public readonly HashSet<string> Identities = new(StringComparer.Ordinal);
        public readonly Queue<string> IdentityQueue = new();
        public readonly HashSet<string> InFlightIdentities = new(StringComparer.Ordinal);
        public readonly HashSet<string> InFlightFiles = new(StringComparer.Ordinal);
    }

    // 最近一次已消费的文件标识/事件标识：旧设备原地覆写同一文件时，靠它识别"上一件残留"。
    private static readonly ConcurrentDictionary<string, ConsumptionState> Consumed = new(StringComparer.OrdinalIgnoreCase);

    private readonly ICollectArchiveStore _archives;
    private readonly ILogger _logger;

    public FileSourceReader(ICollectArchiveStore archives, ILogger logger)
    {
        _archives = archives;
        _logger = logger;
    }

    /// <summary>
    /// 文件源点位的那一次读取：稳定窗口校验 → 读文件 → 归属校验 → 归档 → 按字段/列解析。
    /// 半写、上一件残留、缺列、错误编码等都在解析前/解析时给出明确状态，不把上一件的值记到下一件。
    /// </summary>
    public async Task<FileSourceRead> ReadAsync(
        Station station,
        DateTime triggerTime,
        string palletCode,
        CancellationToken cancellationToken)
    {
        var configuredPath = (station.DataFilePath ?? "").Trim();
        if (configuredPath.Length == 0)
        {
            return FileSourceRead.Failure(
                FileSourceReadStatus.Missing,
                Domain.Constants.ResultCodes.FileSourceFailed,
                "数据文件路径为空");
        }

        var path = ResolvePath(configuredPath, palletCode, station.Code);
        var stabilityMs = Math.Clamp(station.DataFileStabilityWindowMs, 0, 10_000);
        var info = new FileInfo(path);
        var waitDeadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1000, stabilityMs * 3));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            info.Refresh();
            if (!info.Exists)
            {
                return FileSourceRead.Failure(
                    FileSourceReadStatus.Missing,
                    Domain.Constants.ResultCodes.FileSourceFailed,
                    $"数据文件读取失败：文件不存在（{path}）");
            }

            if (stabilityMs <= 0)
            {
                break;
            }

            var ageMs = (DateTime.UtcNow - info.LastWriteTimeUtc).TotalMilliseconds;
            if (ageMs >= stabilityMs)
            {
                break;
            }

            if (DateTime.UtcNow >= waitDeadline)
            {
                return FileSourceRead.Failure(
                    FileSourceReadStatus.Unstable,
                    Domain.Constants.ResultCodes.FileSourceFailed,
                    $"数据文件尚未写完（稳定窗口 {stabilityMs}ms 内仍在变化）：{path}");
            }

            await Task.Delay(Math.Min(25, Math.Max(1, (int)Math.Ceiling(stabilityMs - ageMs))), cancellationToken)
                .ConfigureAwait(false);
        }

        if (info.Length > MaxInputBytes)
        {
            return FileSourceRead.Failure(
                FileSourceReadStatus.TooLarge,
                Domain.Constants.ResultCodes.FileSourceFailed,
                $"数据文件超过 {MaxInputBytes} 字节上限");
        }

        var snapshotLength = info.Length;
        var snapshotMtime = info.LastWriteTimeUtc;
        var snapshotCreation = info.CreationTimeUtc;
        byte[] bytes;
        try
        {
            // FileShare.Read 拒绝与仍在写入的句柄共享：设备还没写完时直接给"正在写入"，
            // 而不是把半截文件读进来当成完整数据。
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            using var buffer = new MemoryStream((int)Math.Min(snapshotLength, MaxInputBytes));
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaxInputBytes)
                {
                    return FileSourceRead.Failure(
                        FileSourceReadStatus.TooLarge,
                        Domain.Constants.ResultCodes.FileSourceFailed,
                        $"数据文件超过 {MaxInputBytes} 字节上限");
                }

                buffer.Write(chunk, 0, read);
            }

            bytes = buffer.ToArray();
        }
        catch (FileNotFoundException)
        {
            return FileSourceRead.Failure(
                FileSourceReadStatus.Missing,
                Domain.Constants.ResultCodes.FileSourceFailed,
                $"数据文件读取失败：文件不存在（{path}）");
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "工站 {Station} 读取数据文件时文件仍在写入或被占用：{Path}", station.Code, path);
            return FileSourceRead.Failure(
                FileSourceReadStatus.Unstable,
                Domain.Constants.ResultCodes.FileSourceFailed,
                $"数据文件正在写入或尚未稳定，无法读取：{ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "工站 {Station} 读取数据文件失败：{Path}", station.Code, path);
            return FileSourceRead.Failure(
                FileSourceReadStatus.IoError,
                Domain.Constants.ResultCodes.FileSourceFailed,
                $"数据文件读取失败：{ex.Message}");
        }

        info.Refresh();
        if (!info.Exists || info.Length != snapshotLength || info.LastWriteTimeUtc != snapshotMtime)
        {
            return FileSourceRead.Failure(
                FileSourceReadStatus.Unstable,
                Domain.Constants.ResultCodes.FileSourceFailed,
                "数据文件在读取过程中发生变化（可能仍在写入），本次不采用");
        }

        if (bytes.Length == 0)
        {
            return FileSourceRead.Failure(
                FileSourceReadStatus.Empty,
                Domain.Constants.ResultCodes.FileSourceFailed,
                "数据文件为空");
        }

        var maxAgeMs = Math.Clamp(station.DataFileMaxAgeMs, 0, 86_400_000);
        if (maxAgeMs > 0)
        {
            var triggerLocal = triggerTime.Kind == DateTimeKind.Utc ? triggerTime.ToLocalTime() : triggerTime;
            var lastWriteLocal = snapshotMtime.ToLocalTime();
            if (triggerLocal > lastWriteLocal
                && (triggerLocal - lastWriteLocal).TotalMilliseconds > maxAgeMs)
            {
                return FileSourceRead.Failure(
                    FileSourceReadStatus.Stale,
                    Domain.Constants.ResultCodes.FileSourceFailed,
                    $"数据文件最后写入时间早于触发时间超过 {maxAgeMs}ms，疑似上一件残留，无法证明属于当前产品，请人工核对");
            }
        }

        var format = station.DataFileFormat;
        var formatText = format == DataFileFormat.Csv ? "csv" : "json";
        var originalFileName = Path.GetFileName(path);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var fingerprint = $"{path}|{snapshotLength}|{snapshotMtime.Ticks}|{snapshotCreation.Ticks}";
        var outcome = FileSourceContentParser.Parse(station, bytes);
        var identityField = (station.DataFileEventField ?? "").Trim();
        var consumptionKey = $"{station.Id}|{Path.GetFullPath(path)}";
        var state = Consumed.GetOrAdd(consumptionKey, _ => new ConsumptionState());

        async Task<FileSourceRead?> ArchiveAndFailAsync(FileSourceReadStatus status, string error)
        {
            var archived = await ArchiveAsync(station, triggerTime, palletCode, bytes, format, originalFileName,
                outcome.Encoding, outcome.EventIdentity, sha256, cancellationToken).ConfigureAwait(false);
            if (!archived.Ok)
            {
                return FileSourceRead.Failure(
                    FileSourceReadStatus.ArchiveFailed,
                    Domain.Constants.ResultCodes.ArchiveFailed,
                    $"原始数据归档失败：{archived.Error}",
                    sourceFormat: formatText,
                    sourceEncoding: outcome.Encoding,
                    originalFileName: originalFileName,
                    sha256: sha256,
                    eventIdentity: outcome.EventIdentity,
                    fileIdentity: fingerprint);
            }

            return FileSourceRead.Failure(
                status,
                Domain.Constants.ResultCodes.FileSourceFailed,
                $"{error}（已归档：{archived.Path}）",
                archived.Path,
                archived.Size,
                archived.Crc,
                formatText,
                outcome.Encoding,
                originalFileName,
                sha256,
                outcome.EventIdentity,
                fingerprint);
        }

        if (outcome.Status is FileSourceReadStatus.FormatError
            or FileSourceReadStatus.EncodingError
            or FileSourceReadStatus.MissingColumn
            or FileSourceReadStatus.TypeMismatch)
        {
            _logger.LogError("工站 {Station} 的数据文件解析失败：{Path} {Error}", station.Code, path, outcome.Error);
            return (await ArchiveAndFailAsync(outcome.Status, outcome.Error ?? "数据文件解析失败").ConfigureAwait(false))!;
        }

        if (outcome.Status == FileSourceReadStatus.IdentityMissing)
        {
            _logger.LogError("工站 {Station} 的数据文件无法证明归属：{Path} {Error}", station.Code, path, outcome.Error);
            return (await ArchiveAndFailAsync(outcome.Status, outcome.Error ?? "数据文件缺少事件标识").ConfigureAwait(false))!;
        }

        if (outcome.Status != FileSourceReadStatus.Ok)
        {
            return FileSourceRead.Failure(
                outcome.Status,
                Domain.Constants.ResultCodes.FileSourceFailed,
                outcome.Error ?? "数据文件解析失败",
                sourceFormat: formatText,
                sourceEncoding: outcome.Encoding,
                originalFileName: originalFileName,
                sha256: sha256,
                eventIdentity: outcome.EventIdentity,
                fileIdentity: fingerprint);
        }

        var hasIdentity = identityField.Length > 0 && !string.IsNullOrWhiteSpace(outcome.EventIdentity);
        var eventIdentity = hasIdentity ? outcome.EventIdentity! : null;
        var fileToken = $"{fingerprint}|{sha256}";

        lock (state.Gate)
        {
            if (eventIdentity is not null)
            {
                if (state.Identities.Contains(eventIdentity) || state.InFlightIdentities.Contains(eventIdentity))
                {
                    _logger.LogWarning(
                        "工站 {Station} 的数据文件事件标识 {Identity} 已消费或正在处理，疑似上一件残留，拒绝记到下一件：{Path}",
                        station.Code, eventIdentity, path);
                    return FileSourceRead.Failure(
                        FileSourceReadStatus.Stale,
                        Domain.Constants.ResultCodes.FileSourceFailed,
                        $"数据文件事件标识「{eventIdentity}」与已消费件相同，疑似上一件残留，无法证明属于当前产品，请人工核对",
                        sourceFormat: formatText,
                        sourceEncoding: outcome.Encoding,
                        originalFileName: originalFileName,
                        sha256: sha256,
                        eventIdentity: outcome.EventIdentity,
                        fileIdentity: fingerprint);
                }

                state.InFlightIdentities.Add(eventIdentity);
            }
            else
            {
                if ((state.LastFingerprint == fingerprint && state.LastSha256 == sha256)
                    || state.InFlightFiles.Contains(fileToken))
                {
                    _logger.LogWarning(
                        "工站 {Station} 的数据文件与上一件已消费文件相同（文件标识与摘要均未变化），疑似上一件残留：{Path}",
                        station.Code, path);
                    return FileSourceRead.Failure(
                        FileSourceReadStatus.Stale,
                        Domain.Constants.ResultCodes.FileSourceFailed,
                        "数据文件与上一件已消费文件相同（文件标识与摘要未变化），疑似上一件残留，无法证明属于当前产品，请人工核对",
                        sourceFormat: formatText,
                        sourceEncoding: outcome.Encoding,
                        originalFileName: originalFileName,
                        sha256: sha256,
                        eventIdentity: outcome.EventIdentity,
                        fileIdentity: fingerprint);
                }

                state.InFlightFiles.Add(fileToken);
            }
        }

        var committed = false;
        (bool Ok, string Path, long Size, uint Crc, string? Error) archivedResult;
        try
        {
            archivedResult = await ArchiveAsync(station, triggerTime, palletCode, bytes, format, originalFileName,
                outcome.Encoding, outcome.EventIdentity, sha256, cancellationToken).ConfigureAwait(false);
            if (!archivedResult.Ok)
            {
                _logger.LogError("工站 {Station} 原始数据归档失败", station.Code);
                return FileSourceRead.Failure(
                    FileSourceReadStatus.ArchiveFailed,
                    Domain.Constants.ResultCodes.ArchiveFailed,
                    $"原始数据归档失败：{archivedResult.Error}",
                    sourceFormat: formatText,
                    sourceEncoding: outcome.Encoding,
                    originalFileName: originalFileName,
                    sha256: sha256,
                    eventIdentity: outcome.EventIdentity,
                    fileIdentity: fingerprint);
            }

            lock (state.Gate)
            {
                state.LastFingerprint = fingerprint;
                state.LastSha256 = sha256;
                if (eventIdentity is not null)
                {
                    state.InFlightIdentities.Remove(eventIdentity);
                    if (state.Identities.Add(eventIdentity))
                    {
                        state.IdentityQueue.Enqueue(eventIdentity);
                        while (state.Identities.Count > MaxIdentityHistory)
                        {
                            var oldest = state.IdentityQueue.Dequeue();
                            state.Identities.Remove(oldest);
                        }
                    }
                }
                else
                {
                    state.InFlightFiles.Remove(fileToken);
                }

                committed = true;
            }
        }
        finally
        {
            if (!committed)
            {
                lock (state.Gate)
                {
                    if (eventIdentity is not null)
                    {
                        state.InFlightIdentities.Remove(eventIdentity);
                    }
                    else
                    {
                        state.InFlightFiles.Remove(fileToken);
                    }
                }
            }
        }

        foreach (var (name, field) in outcome.MissingFields)
        {
            _logger.LogWarning(
                "工站 {Station} 的点位 {Tag} 在数据文件里取不到{Kind} {Field}",
                station.Code, name, format == DataFileFormat.Csv ? "列" : "字段", field);
        }

        return new FileSourceRead(
            outcome.Values,
            archivedResult.Path,
            archivedResult.Size,
            archivedResult.Crc,
            Status: FileSourceReadStatus.Ok,
            SourceFormat: formatText,
            SourceEncoding: outcome.Encoding,
            OriginalFileName: originalFileName,
            Sha256: sha256,
            EventIdentity: outcome.EventIdentity,
            FileIdentity: fingerprint);
    }

    private async Task<(bool Ok, string Path, long Size, uint Crc, string? Error)> ArchiveAsync(
        Station station,
        DateTime triggerTime,
        string palletCode,
        byte[] bytes,
        DataFileFormat format,
        string originalFileName,
        string encoding,
        string? eventIdentity,
        string sha256,
        CancellationToken cancellationToken)
    {
        try
        {
            var written = await _archives.WriteWithMetadataAsync(
                new CollectArchiveWriteRequest(
                    triggerTime,
                    palletCode,
                    station.Id,
                    bytes,
                    format,
                    originalFileName,
                    encoding,
                    eventIdentity,
                    sha256),
                cancellationToken).ConfigureAwait(false);
            return (true, written.RelativePath, written.FileSize, written.Crc32, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "工站 {Station} 原始数据归档失败", station.Code);
            return (false, "", 0, 0, ex.Message);
        }
    }

    private static string ResolvePath(string configuredPath, string palletCode, string stationCode)
    {
        if (!configuredPath.Contains('{'))
        {
            return configuredPath;
        }

        return configuredPath
            .Replace("{palletCode}", SafeToken(palletCode), StringComparison.OrdinalIgnoreCase)
            .Replace("{stationCode}", SafeToken(stationCode), StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeToken(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (value ?? "").Select(ch => invalid.Contains(ch) || ch == '/' || ch == '\\' ? '_' : ch).ToArray();
        var text = new string(chars).Trim();
        return text.Length == 0 ? "unknown" : text;
    }
}
