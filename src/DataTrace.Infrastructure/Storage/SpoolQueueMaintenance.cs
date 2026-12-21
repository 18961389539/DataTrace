using System.Text;
using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>补传队列维护策略：失败上限、毒丸隔离、容量告警阈值。</summary>
public sealed record SpoolMaintenancePolicy(
    int MaxFailureCount = 5,
    long MaxBacklogBytes = 2L * 1024 * 1024 * 1024,
    long MaxEntryBytes = 256L * 1024 * 1024,
    double AlertBacklogRatio = 0.8,
    string QuarantineDirectoryName = "quarantine")
{
    public SpoolMaintenancePolicy Normalize()
    {
        var failures = MaxFailureCount <= 0 ? 5 : MaxFailureCount;
        var backlog = MaxBacklogBytes <= 0 ? 2L * 1024 * 1024 * 1024 : MaxBacklogBytes;
        var entry = MaxEntryBytes <= 0 ? 256L * 1024 * 1024 : MaxEntryBytes;
        var ratio = AlertBacklogRatio is <= 0 or > 1 ? 0.8 : AlertBacklogRatio;
        var dir = string.IsNullOrWhiteSpace(QuarantineDirectoryName) ? "quarantine" : QuarantineDirectoryName;
        return this with { MaxFailureCount = failures, MaxBacklogBytes = backlog, MaxEntryBytes = entry, AlertBacklogRatio = ratio, QuarantineDirectoryName = dir };
    }
}

public enum SpoolQuarantineKind
{
    PoisonPill = 0,
    CorruptFile = 1,
    Oversize = 2
}

public sealed record SpoolQuarantineRecord(
    string FileName,
    string QuarantinedFileName,
    SpoolQuarantineKind Kind,
    string Reason,
    int FailureCount,
    long SizeBytes,
    DateTimeOffset QuarantinedAtUtc,
    string? SerialNo = null,
    string? PalletCode = null,
    int? StationId = null,
    string? StationCode = null,
    string? EventIdentity = null,
    long? RecordId = null,
    string? MonthKey = null,
    long? DeviceEventId = null,
    string? FailureStage = null,
    string? IndexEntryId = null);

public sealed record SpoolQueueAlert(
    string Kind,
    string Level,
    string Message,
    string? FileName,
    DateTimeOffset AtUtc);

public sealed class SpoolMaintenanceReport
{
    public DateTimeOffset ScannedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int PendingEntries { get; init; }
    public long PendingBytes { get; init; }
    public int FailedEntries { get; init; }
    public int QuarantinedThisRun { get; init; }
    public IReadOnlyList<SpoolQuarantineRecord> Quarantined { get; init; } = [];
    public IReadOnlyList<SpoolQueueAlert> Alerts { get; init; } = [];
}

public sealed record SpoolReplayOutcome(
    string FileName,
    bool Success,
    bool Quarantined,
    string? Error,
    int Attempts);

/// <summary>
/// 补传队列运维：失败次数上限、毒丸/损坏文件隔离、手动重放/删除、失败清单导出与自动告警。
/// </summary>
public sealed class SpoolQueueMaintenanceService
{
    private const string PayloadSuffix = ".spool.json";
    private const string FailureSuffix = ".err.json";
    private readonly string _root;
    private readonly ISpoolStore _store;
    private readonly SpoolMaintenancePolicy _policy;
    private readonly Action<SpoolQueueAlert>? _alertSink;
    private readonly object _alertsGate = new();
    private readonly List<SpoolQueueAlert> _alerts = [];

    public SpoolQueueMaintenanceService(
        string spoolRoot,
        ISpoolStore store,
        SpoolMaintenancePolicy? policy = null,
        Action<SpoolQueueAlert>? alertSink = null)
    {
        _root = spoolRoot;
        _store = store;
        _policy = (policy ?? new SpoolMaintenancePolicy()).Normalize();
        _alertSink = alertSink;
    }

    public SpoolMaintenancePolicy Policy => _policy;
    public string QuarantineDirectory => Path.Combine(_root, _policy.QuarantineDirectoryName);

    public IReadOnlyList<SpoolQueueAlert> RecentAlerts
    {
        get { lock (_alertsGate) return _alerts.ToList(); }
    }

    public async Task<SpoolMaintenanceReport> ScanAndQuarantineAsync(CancellationToken cancellationToken = default)
    {
        var quarantined = new List<SpoolQuarantineRecord>();
        long pendingBytes = 0;
        var pending = 0;
        var failed = 0;

        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*" + PayloadSuffix).OrderBy(x => x, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                var info = new FileInfo(file);
                if (info.Length > _policy.MaxEntryBytes)
                {
                    quarantined.Add(Quarantine(name, SpoolQuarantineKind.Oversize, $"单文件 {info.Length} 字节超过上限 {_policy.MaxEntryBytes}", 0));
                    continue;
                }

                var failure = await ReadFailureAsync(name, cancellationToken).ConfigureAwait(false);
                if (failure.Attempts > 0)
                {
                    failed++;
                }

                var corruptReason = ValidatePayload(file);
                if (corruptReason is not null)
                {
                    quarantined.Add(Quarantine(name, SpoolQuarantineKind.CorruptFile, corruptReason, failure.Attempts));
                    continue;
                }

                if (failure.Attempts >= _policy.MaxFailureCount)
                {
                    quarantined.Add(Quarantine(name, SpoolQuarantineKind.PoisonPill, $"连续失败 {failure.Attempts} 次（上限 {_policy.MaxFailureCount}）：{failure.Error}", failure.Attempts));
                    continue;
                }

                pending++;
                pendingBytes += info.Length;
            }
        }

        var alerts = new List<SpoolQueueAlert>();
        if (pendingBytes >= (long)(_policy.MaxBacklogBytes * _policy.AlertBacklogRatio))
        {
            alerts.Add(Raise(new SpoolQueueAlert(
                "SpoolBacklogHigh", "Warning",
                $"补传队列占用 {pendingBytes} 字节，已超过阈值 {_policy.MaxBacklogBytes} 的 {_policy.AlertBacklogRatio:P0}",
                null, DateTimeOffset.UtcNow)));
        }

        foreach (var record in quarantined)
        {
            alerts.Add(Raise(new SpoolQueueAlert(
                record.Kind == SpoolQuarantineKind.PoisonPill ? "SpoolPoisonPillQuarantined" : "SpoolFileQuarantined",
                "Warning",
                $"补传文件已隔离（{record.Kind}）：{record.FileName}，原因：{record.Reason}",
                record.FileName,
                DateTimeOffset.UtcNow)));
        }

        return new SpoolMaintenanceReport
        {
            PendingEntries = pending,
            PendingBytes = pendingBytes,
            FailedEntries = failed,
            QuarantinedThisRun = quarantined.Count,
            Quarantined = quarantined,
            Alerts = alerts
        };
    }

    /// <summary>手动重放单条：成功后删除；失败计数达到上限时自动隔离为毒丸。</summary>
    public async Task<SpoolReplayOutcome> ReplayAsync(
        string fileName,
        Func<CollectSaveRequest, CancellationToken, Task> replay,
        CancellationToken cancellationToken = default)
    {
        var payloadPath = ResolvePayload(fileName);
        if (!File.Exists(payloadPath))
        {
            return new SpoolReplayOutcome(fileName, false, false, "补传文件不存在", 0);
        }

        var corrupt = ValidatePayload(payloadPath);
        if (corrupt is not null)
        {
            Quarantine(fileName, SpoolQuarantineKind.CorruptFile, corrupt, 0);
            return new SpoolReplayOutcome(fileName, false, true, corrupt, 0);
        }

        var request = await _store.ReadOneAsync(fileName, cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            Quarantine(fileName, SpoolQuarantineKind.CorruptFile, "缓存文件无法解析", 0);
            return new SpoolReplayOutcome(fileName, false, true, "缓存文件无法解析", 0);
        }

        try
        {
            await replay(request, cancellationToken).ConfigureAwait(false);
            await _store.DeleteAsync(fileName, cancellationToken).ConfigureAwait(false);
            DeleteFailureSidecar(fileName);
            return new SpoolReplayOutcome(fileName, true, false, null, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _store.NoteFailureAsync(fileName, ex.Message, cancellationToken).ConfigureAwait(false);
            var failure = await ReadFailureAsync(fileName, cancellationToken).ConfigureAwait(false);
            if (failure.Attempts >= _policy.MaxFailureCount)
            {
                Quarantine(fileName, SpoolQuarantineKind.PoisonPill, $"连续失败 {failure.Attempts} 次：{ex.Message}", failure.Attempts);
                Raise(new SpoolQueueAlert(
                    "SpoolPoisonPillQuarantined", "Warning",
                    $"补传文件 {fileName} 连续失败 {failure.Attempts} 次，已隔离",
                    fileName, DateTimeOffset.UtcNow));
                return new SpoolReplayOutcome(fileName, false, true, ex.Message, failure.Attempts);
            }

            return new SpoolReplayOutcome(fileName, false, false, ex.Message, failure.Attempts);
        }
    }

    public async Task<IReadOnlyList<SpoolReplayOutcome>> ReplayAllAsync(
        Func<CollectSaveRequest, CancellationToken, Task> replay,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<SpoolReplayOutcome>();
        if (!Directory.Exists(_root))
        {
            return outcomes;
        }

        foreach (var name in Directory.EnumerateFiles(_root, "*" + PayloadSuffix).Select(Path.GetFileName).Where(n => n is not null).Cast<string>().OrderBy(x => x, StringComparer.Ordinal).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcomes.Add(await ReplayAsync(name, replay, cancellationToken).ConfigureAwait(false));
        }

        return outcomes;
    }

    /// <summary>手动删除一条待补传文件及其失败旁车。</summary>
    public async Task<bool> DeleteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var payloadPath = ResolvePayload(fileName);
        if (!File.Exists(payloadPath))
        {
            return false;
        }

        await _store.DeleteAsync(fileName, cancellationToken).ConfigureAwait(false);
        DeleteFailureSidecar(fileName);
        return !File.Exists(payloadPath);
    }

    /// <summary>导出失败清单 CSV（含当前队列失败条目与已隔离记录）。</summary>
    public async Task<string> ExportFailureListAsync(string outputPath, CancellationToken cancellationToken = default)
    {
        var entries = await _store.ListEntriesAsync(cancellationToken).ConfigureAwait(false);
        var builder = new StringBuilder();
        builder.AppendLine("FileName,CreatedAt,MonthKey,StationCode,PalletCode,SerialNo,Attempts,LastAttemptAt,LastError");
        foreach (var entry in entries.Where(e => e.Attempts > 0 || !string.IsNullOrWhiteSpace(e.LastError)))
        {
            builder.AppendLine(string.Join(",",
                Csv(entry.FileName),
                entry.CreatedAt.ToString("O"),
                Csv(entry.MonthKey),
                Csv(entry.StationCode),
                Csv(entry.PalletCode),
                Csv(entry.SerialNo),
                entry.Attempts,
                entry.LastAttemptAt?.ToString("O") ?? "",
                Csv(entry.LastError ?? "")));
        }

        foreach (var record in ListQuarantined())
        {
            builder.AppendLine(string.Join(",",
                Csv(record.FileName),
                record.QuarantinedAtUtc.ToString("O"),
                "", "", "", "",
                record.FailureCount,
                record.QuarantinedAtUtc.ToString("O"),
                Csv($"QUARANTINED[{record.Kind}]: {record.Reason}")));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await File.WriteAllTextAsync(outputPath, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken).ConfigureAwait(false);
        return outputPath;
    }

    public IReadOnlyList<SpoolQuarantineRecord> ListQuarantined()
    {
        if (!Directory.Exists(QuarantineDirectory))
        {
            return [];
        }

        var byFile = new Dictionary<string, SpoolQuarantineRecord>(StringComparer.Ordinal);
        var indexPath = Path.Combine(QuarantineDirectory, "quarantine.index.jsonl");
        if (File.Exists(indexPath))
        {
            try
            {
                foreach (var line in File.ReadLines(indexPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var indexed = JsonSerializer.Deserialize<SpoolQuarantineRecord>(line, JsonOptions);
                        if (indexed is not null)
                        {
                            byFile[indexed.QuarantinedFileName] = indexed;
                        }
                    }
                    catch (JsonException)
                    {
                        // 单行索引损坏不阻断其他隔离记录展示。
                    }
                }
            }
            catch (IOException)
            {
            }
        }

        foreach (var meta in Directory.EnumerateFiles(QuarantineDirectory, "*.quarantine.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            try
            {
                var record = JsonSerializer.Deserialize<SpoolQuarantineRecord>(File.ReadAllText(meta), JsonOptions);
                if (record is not null)
                {
                    byFile[record.QuarantinedFileName] = record;
                }
            }
            catch
            {
                // 损坏的隔离元数据不阻断清单展示。
            }
        }

        return byFile.Values.OrderBy(x => x.QuarantinedAtUtc).ToList();
    }

    private SpoolQuarantineRecord Quarantine(string fileName, SpoolQuarantineKind kind, string reason, int failureCount)
    {
        Directory.CreateDirectory(QuarantineDirectory);
        var payloadPath = ResolvePayload(fileName);
        var metadata = ExtractAssociation(payloadPath, fileName);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var quarantinedName = $"{stamp}_{fileName}";
        long size = 0;
        if (File.Exists(payloadPath))
        {
            size = new FileInfo(payloadPath).Length;
            var target = Path.Combine(QuarantineDirectory, quarantinedName);
            File.Move(payloadPath, target, overwrite: true);
            var sidecar = payloadPath + FailureSuffix;
            if (File.Exists(sidecar))
            {
                File.Move(sidecar, target + FailureSuffix, overwrite: true);
            }
        }

        var record = new SpoolQuarantineRecord(
            fileName,
            quarantinedName,
            kind,
            reason,
            failureCount,
            size,
            DateTimeOffset.UtcNow,
            metadata.SerialNo,
            metadata.PalletCode,
            metadata.StationId,
            metadata.StationCode,
            metadata.EventIdentity,
            metadata.RecordId,
            metadata.MonthKey,
            metadata.DeviceEventId,
            kind == SpoolQuarantineKind.PoisonPill ? "replay" : "spool_quarantine",
            Guid.NewGuid().ToString("N"));
        File.WriteAllText(
            Path.Combine(QuarantineDirectory, quarantinedName + ".quarantine.json"),
            JsonSerializer.Serialize(record, JsonOptions));

        // 追加式隔离索引：保留文件、原因和关联号（流水/托盘/工站/事件号/月库记录 ID），便于事后核对。
        try
        {
            var indexPath = Path.Combine(QuarantineDirectory, "quarantine.index.jsonl");
            var line = JsonSerializer.Serialize(record, IndexJsonOptions) + Environment.NewLine;
            File.AppendAllText(indexPath, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        // 从缓存索引/清单中移除并扣减容量账本，避免已隔离文件继续计入积压。
        try
        {
            _store.DeleteAsync(fileName).GetAwaiter().GetResult();
            var ledger = new StorageUsageLedger(_root, StorageFileKind.Spool, _policy.MaxBacklogBytes, 0);
            ledger.EnsureReadyAsync().GetAwaiter().GetResult();
            ledger.AdjustDeleteAsync(size, size > 0 ? 1 : 0).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }

        return record;
    }

    private static (string? SerialNo, string? PalletCode, int? StationId, string? StationCode, string? EventIdentity,
        long? RecordId, string? MonthKey, long? DeviceEventId) ExtractAssociation(string payloadPath, string fileName)
    {
        string? serial = null, pallet = null, stationCode = null, eventIdentity = null, monthKey = null;
        int? stationId = null;
        long? recordId = null, deviceEventId = null;
        if (File.Exists(payloadPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(payloadPath));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (TryString(root, "monthKey", out var month)) monthKey = month;
                    if (TryLong(root, "confirmationDeviceEventId", out var eventId)) deviceEventId = eventId;
                    if (TryProperty(root, "record", out var record) && record.ValueKind == JsonValueKind.Object)
                    {
                        if (TryString(record, "serialNo", out var s)) serial = s;
                        if (TryString(record, "palletCode", out var p)) pallet = p;
                        if (TryInt(record, "stationId", out var sid)) stationId = sid;
                        if (TryString(record, "stationCode", out var sc)) stationCode = sc;
                        if (TryString(record, "eventIdentity", out var ev)) eventIdentity = ev;
                        if (TryLong(record, "id", out var rid) && rid > 0) recordId = rid;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        if (serial is null || stationId is null)
        {
            // 损坏文件仍可从命名规则关联：yyyyMMddHHmmssfff_{serial}_{stationId}_{guid}.spool.json
            var baseName = fileName.EndsWith(".spool.json", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".spool.json".Length]
                : fileName;
            var parts = baseName.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (serial is null && parts.Length >= 2)
            {
                serial = parts[1];
            }

            if (stationId is null && parts.Length >= 3 && int.TryParse(parts[2], out var parsedStation))
            {
                stationId = parsedStation;
            }
        }

        return (serial, pallet, stationId, stationCode, eventIdentity, recordId, monthKey, deviceEventId);
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement property)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in element.EnumerateObject())
            {
                if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    property = candidate.Value;
                    return true;
                }
            }
        }

        property = default;
        return false;
    }

    private static bool TryString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!TryProperty(element, name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return TryProperty(element, name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

    private static bool TryLong(JsonElement element, string name, out long value)
    {
        value = 0;
        return TryProperty(element, name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value);
    }

    private void DeleteFailureSidecar(string fileName)
    {
        var sidecar = ResolvePayload(fileName) + FailureSuffix;
        if (File.Exists(sidecar))
        {
            File.Delete(sidecar);
        }
    }

    private string ResolvePayload(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
        {
            throw new InvalidDataException($"非法补传文件名：{fileName}");
        }

        return Path.Combine(_root, fileName);
    }

    private static string? ValidatePayload(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "缓存文件根节点不是对象";
            }

            var hasRecord = doc.RootElement.EnumerateObject().Any(p => string.Equals(p.Name, "record", StringComparison.OrdinalIgnoreCase));
            if (!hasRecord)
            {
                return "缓存文件缺少采集记录";
            }

            return null;
        }
        catch (JsonException ex)
        {
            return $"缓存文件 JSON 损坏：{ex.Message}";
        }
        catch (IOException ex)
        {
            return $"缓存文件读取失败：{ex.Message}";
        }
    }

    private async Task<(int Attempts, DateTime? LastAttemptAt, string? Error)> ReadFailureAsync(string fileName, CancellationToken cancellationToken)
    {
        var path = ResolvePayload(fileName) + FailureSuffix;
        if (!File.Exists(path))
        {
            return (0, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
            var root = doc.RootElement;
            var attempts = root.TryGetProperty("Attempts", out var a) || root.TryGetProperty("attempts", out a) ? a.GetInt32() : 0;
            var error = root.TryGetProperty("Error", out var e) || root.TryGetProperty("error", out e) ? e.GetString() : null;
            return (attempts, null, error);
        }
        catch
        {
            return (1, null, "失败旁车文件损坏");
        }
    }

    private SpoolQueueAlert Raise(SpoolQueueAlert alert)
    {
        lock (_alertsGate)
        {
            _alerts.Add(alert);
            if (_alerts.Count > 100)
            {
                _alerts.RemoveRange(0, _alerts.Count - 100);
            }
        }

        _alertSink?.Invoke(alert);
        return alert;
    }

    private static string Csv(string value)
        => value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
}
