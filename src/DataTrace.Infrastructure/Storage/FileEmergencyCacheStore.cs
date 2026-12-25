using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 预分配日志式应急缓存：每层（独立物理磁盘 / 备用网络存储）一个固定日志文件。
/// 写入先校验空间，再一次性写入并回读比对哈希，只有完全一致的记录才算可靠保存；
/// 掉电留下的半截记录因页脚/哈希不匹配在重启扫描时被忽略，绝不当作已保存数据确认 PLC。
/// </summary>
public sealed class FileEmergencyCacheStore : IEmergencyCacheStore
{
    public const string JournalFileName = "emergency.journal";

    private readonly IReadOnlyList<TierJournal> _tiers;

    public FileEmergencyCacheStore(IEnumerable<EmergencyCacheTier> tiers)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        _tiers = tiers
            .Where(tier => !string.IsNullOrWhiteSpace(tier.Directory))
            .Select(tier => new TierJournal(tier))
            .ToList();
    }

    public static FileEmergencyCacheStore FromOptions(StorageCapacityOptions options, DataRootPaths paths)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = options.Normalize();
        var tiers = new List<EmergencyCacheTier>();
        if (!string.IsNullOrWhiteSpace(normalized.EmergencyCachePath))
        {
            tiers.Add(new EmergencyCacheTier(
                "local-emergency",
                DataRootPaths.ResolveOptional(paths.Root, normalized.EmergencyCachePath)!,
                normalized.EmergencyCacheMaxBytes,
                normalized.EmergencyPreallocateBytes,
                IsNetwork: false));
        }

        if (!string.IsNullOrWhiteSpace(normalized.EmergencyNetworkPath))
        {
            tiers.Add(new EmergencyCacheTier(
                "network-standby",
                DataRootPaths.ResolveOptional(paths.Root, normalized.EmergencyNetworkPath)!,
                normalized.EmergencyCacheMaxBytes,
                normalized.EmergencyPreallocateBytes,
                IsNetwork: true));
        }

        return new FileEmergencyCacheStore(tiers);
    }

    public bool IsConfigured => _tiers.Count > 0;

    public async Task<EmergencyCacheSaveResult> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_tiers.Count == 0)
        {
            throw new EmergencyCacheUnavailableException("未配置应急缓存目录（独立磁盘或备用网络存储）");
        }

        var errors = new List<Exception>();
        foreach (var tier in _tiers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await tier.SaveAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add(ex);
            }
        }

        throw new EmergencyCacheUnavailableException(
            $"全部 {_tiers.Count} 层应急缓存均不可用：{string.Join("；", errors.Select(x => x.Message))}",
            new AggregateException(errors));
    }

    public async Task<IReadOnlyList<EmergencyCacheEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<EmergencyCacheEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tier in _tiers)
        {
            try
            {
                foreach (var entry in await tier.ListAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (seen.Add(entry.Id))
                    {
                        result.Add(entry);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 单层应急缓存不可用（例如独立盘未挂载）时继续读取其他层，不能掩盖备用网络存储里的数据。
            }
        }

        return result
            .OrderBy(entry => entry.SavedAtUtc)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<CollectSaveRequest?> ReadOneAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var tier in _tiers)
        {
            try
            {
                var request = await tier.ReadAsync(id, cancellationToken).ConfigureAwait(false);
                if (request is not null)
                {
                    return request;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        foreach (var tier in _tiers)
        {
            try
            {
                await tier.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public Task<EmergencyCacheSnapshot> DescribeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Describe());

    public EmergencyCacheSnapshot Describe()
    {
        if (_tiers.Count == 0)
        {
            return EmergencyCacheSnapshot.Disabled with { SampledAt = DateTime.Now };
        }

        var statuses = _tiers.Select(tier => tier.GetStatus()).ToList();
        return new EmergencyCacheSnapshot(
            Configured: true,
            AnyHealthy: statuses.Any(status => status.Healthy),
            EntryCount: statuses.Sum(status => status.EntryCount),
            UsedBytes: statuses.Sum(status => status.UsedBytes),
            CapacityBytes: statuses.Sum(status => status.CapacityBytes),
            Tiers: statuses,
            SampledAt: DateTime.Now);
    }

    public async Task<EmergencyCacheFailureState> NoteFailureAsync(
        string id,
        string error,
        DateTimeOffset? nextAttemptAtUtc = null,
        bool requireManualReview = false,
        DateTimeOffset? attemptedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var tier in _tiers)
            {
                try
                {
                    var recorded = await tier.NoteFailureAsync(
                        id, error, nextAttemptAtUtc, requireManualReview, attemptedAtUtc, cancellationToken)
                        .ConfigureAwait(false);
                    if (recorded is not null)
                    {
                        return recorded;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return new EmergencyCacheFailureState(
            1,
            TruncateError(error),
            attemptedAtUtc ?? DateTimeOffset.UtcNow,
            nextAttemptAtUtc,
            requireManualReview);
    }

    public async Task ClearFailureAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        foreach (var tier in _tiers)
        {
            try
            {
                await tier.ClearFailureAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string TruncateError(string? error)
    {
        var text = string.IsNullOrWhiteSpace(error) ? "未知错误" : error.Trim();
        return text.Length <= 512 ? text : text[..512];
    }

    private sealed class TierJournal
    {
        private const int HeaderSize = 52;
        private const int FooterSize = 4;
        private const int RecordOverhead = HeaderSize + FooterSize;
        private static readonly byte[] Magic = [(byte)'D', (byte)'T', (byte)'E', (byte)'C'];
        private static readonly byte[] Footer = [(byte)'E', (byte)'N', (byte)'D', (byte)'1'];
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            WriteIndented = false
        };

        private readonly EmergencyCacheTier _tier;
        private readonly string _journalPath;
        private readonly string _failureDirectory;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, LiveEntry> _live = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EmergencyCacheFailureState> _failures = new(StringComparer.Ordinal);

        private bool _initialized;
        private bool _healthy;
        private string? _lastError;
        private long _capacity;
        private long _preallocatedBytes;
        private long _fileLength;
        private long _offset;
        private long _sequence;

        public TierJournal(EmergencyCacheTier tier)
        {
            _tier = tier;
            _journalPath = Path.Combine(tier.Directory, JournalFileName);
            _failureDirectory = Path.Combine(tier.Directory, "failures");
            _capacity = tier.CapacityBytes > 0 ? tier.CapacityBytes : 16L * 1024 * 1024;
            _preallocatedBytes = tier.PreallocateBytes > 0 ? Math.Min(tier.PreallocateBytes, _capacity) : _capacity;
            InitializeSync();
        }

        private void InitializeSync()
        {
            _gate.Wait();
            try
            {
                TryInitializeUnsafe();
            }
            finally
            {
                _gate.Release();
            }
        }

        private void TryInitializeUnsafe()
        {
            try
            {
                Directory.CreateDirectory(_tier.Directory);
                if (File.Exists(_journalPath) && Directory.Exists(_journalPath))
                {
                    throw new IOException($"应急缓存日志路径是目录：{_journalPath}");
                }

                using (var stream = new FileStream(
                           _journalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                           4096, FileOptions.WriteThrough))
                {
                    var existingLength = stream.Length;
                    var desiredPreallocate = _tier.PreallocateBytes > 0 ? _tier.PreallocateBytes : _capacity;
                    var targetLength = Math.Max(existingLength, Math.Min(desiredPreallocate, _capacity));
                    if (targetLength > existingLength)
                    {
                        // 预分配：先把文件扩展到目标长度并落盘一个字节，确保空间已经真实分配，
                        // 后续在磁盘写满时仍可写入这块已分配的应急日志。
                        stream.SetLength(targetLength);
                        if (targetLength > 0)
                        {
                            stream.Seek(targetLength - 1, SeekOrigin.Begin);
                            stream.WriteByte(0);
                        }

                        stream.Flush(flushToDisk: true);
                    }

                    _fileLength = stream.Length;
                    _preallocatedBytes = Math.Min(_fileLength, desiredPreallocate);
                    _capacity = Math.Max(_capacity, _fileLength);
                }

                _live.Clear();
                _failures.Clear();
                _offset = ScanRecords();
                LoadFailuresUnsafe();
                _initialized = true;
                _healthy = true;
                _lastError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                           or InvalidDataException or ArgumentException or NotSupportedException)
            {
                _initialized = true;
                _healthy = false;
                _lastError = ex.Message;
            }
        }

        private long ScanRecords()
        {
            using var stream = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var scanLimit = Math.Min(stream.Length, _capacity);
            long offset = 0;
            long maxSequence = 0;
            var header = new byte[HeaderSize];
            var footer = new byte[FooterSize];
            var actualHash = new byte[32];

            while (offset + RecordOverhead <= scanLimit)
            {
                stream.Seek(offset, SeekOrigin.Begin);
                if (!ReadFully(stream, header))
                {
                    break;
                }

                if (!header.AsSpan(0, 4).SequenceEqual(Magic) || header[4] != 1)
                {
                    break;
                }

                var sequence = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8, 8));
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16, 4));
                if (length < 0 || length > scanLimit - offset - RecordOverhead)
                {
                    break;
                }

                var payload = new byte[length];
                if (!ReadFully(stream, payload) || !ReadFully(stream, footer))
                {
                    break;
                }

                if (!footer.AsSpan().SequenceEqual(Footer))
                {
                    break;
                }

                var expectedHash = header.AsSpan(20, 32);
                SHA256.HashData(payload, actualHash);
                if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                {
                    break;
                }

                EmergencyJournalPayload? record;
                try
                {
                    record = JsonSerializer.Deserialize<EmergencyJournalPayload>(payload, JsonOptions);
                }
                catch (JsonException)
                {
                    break;
                }

                if (record is null || string.IsNullOrWhiteSpace(record.Id))
                {
                    break;
                }

                if (string.Equals(record.Kind, RecordKinds.Tombstone, StringComparison.Ordinal))
                {
                    _live.Remove(record.Id);
                }
                else if (record.Request is not null)
                {
                    _live[record.Id] = new LiveEntry(
                        record.Id,
                        record.SavedAtUtc,
                        length,
                        Convert.ToHexString(actualHash).ToLowerInvariant(),
                        record.Request);
                }

                maxSequence = Math.Max(maxSequence, sequence);
                offset += RecordOverhead + length;
            }

            _sequence = maxSequence;
            return offset;
        }

        private static bool ReadFully(Stream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = stream.Read(buffer, read, buffer.Length - read);
                if (count <= 0)
                {
                    return false;
                }

                read += count;
            }

            return true;
        }

        public async Task<EmergencyCacheSaveResult> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                cancellationToken.ThrowIfCancellationRequested();

                var savedAt = DateTime.UtcNow;
                var id = $"{savedAt:yyyyMMddHHmmssfff}_{Sanitize(request.Record.SerialNo)}_{Guid.NewGuid():N}";
                var payload = new EmergencyJournalPayload(id, RecordKinds.Request, savedAt, request);
                var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
                var sequence = ++_sequence;
                var (recordBytes, sha256) = BuildRecord(sequence, payloadBytes);
                if (_offset + recordBytes.Length > _capacity)
                {
                    _sequence--;
                    throw new IOException(
                        $"应急缓存日志空间已满（层 {_tier.Name}，已用 {_offset}，本次 {recordBytes.Length}，上限 {_capacity} 字节）");
                }

                // 写入与回读校验一旦开始就完整做完：不能因取消留下半截记录后返回成功。
                await WriteRecordUnsafeAsync(recordBytes, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                _offset += recordBytes.Length;
                _live[id] = new LiveEntry(id, savedAt, payloadBytes.Length, sha256, request);
                _lastError = null;
                _healthy = true;
                return new EmergencyCacheSaveResult(id, _tier.Name, savedAt, payloadBytes.Length, sha256);
            }
            finally
            {
                _gate.Release();
            }
        }

        private static (byte[] Record, string Sha256) BuildRecord(long sequence, byte[] payload)
        {
            var record = new byte[RecordOverhead + payload.Length];
            Magic.CopyTo(record, 0);
            record[4] = 1;
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8, 8), sequence);
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16, 4), payload.Length);
            var hash = SHA256.HashData(payload);
            hash.CopyTo(record.AsSpan(20, 32));
            payload.CopyTo(record.AsSpan(HeaderSize, payload.Length));
            Footer.CopyTo(record, HeaderSize + payload.Length);
            return (record, Convert.ToHexString(hash).ToLowerInvariant());
        }

        private async Task WriteRecordUnsafeAsync(byte[] record, CancellationToken cancellationToken)
        {
            var needed = _offset + record.Length;
            if (needed > _fileLength)
            {
                using var grow = new FileStream(
                    _journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
                    4096, FileOptions.WriteThrough);
                grow.SetLength(needed);
                grow.Flush(flushToDisk: true);
                _fileLength = needed;
            }

            using (var stream = new FileStream(
                       _journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
                       4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                stream.Seek(_offset, SeekOrigin.Begin);
                await stream.WriteAsync(record.AsMemory(0, record.Length), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // 回读逐字节比对：只有真正落到介质且内容一致，才允许上层认为已可靠保存。
            using (var verify = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                verify.Seek(_offset, SeekOrigin.Begin);
                var readBack = new byte[record.Length];
                if (!ReadFully(verify, readBack) || !readBack.AsSpan().SequenceEqual(record))
                {
                    throw new IOException($"应急缓存写入回读校验失败（层 {_tier.Name}，偏移 {_offset}）");
                }
            }
        }

        public async Task DeleteAsync(string id, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                _failures.Remove(id);
                TryDeleteFailureFileUnsafe(id);
                if (!_live.Remove(id))
                {
                    return;
                }

                // 追加墓碑记录：写入小、无需重写整个日志，也避免掉电时丢失其他未补传记录。
                var payload = new EmergencyJournalPayload(id, RecordKinds.Tombstone, DateTime.UtcNow, null);
                var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
                var (recordBytes, _) = BuildRecord(++_sequence, payloadBytes);
                if (_offset + recordBytes.Length > _capacity)
                {
                    _sequence--;
                    return;
                }

                try
                {
                    await WriteRecordUnsafeAsync(recordBytes, cancellationToken).ConfigureAwait(false);
                    _offset += recordBytes.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _sequence = Math.Max(0, _sequence - 1);
                    _lastError = ex.Message;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<EmergencyCacheFailureState?> NoteFailureAsync(
            string id,
            string error,
            DateTimeOffset? nextAttemptAtUtc,
            bool requireManualReview,
            DateTimeOffset? attemptedAtUtc,
            CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                if (!_live.ContainsKey(id))
                {
                    return null;
                }

                _failures.TryGetValue(id, out var previous);
                var next = new EmergencyCacheFailureState(
                    (previous?.Attempts ?? 0) + 1,
                    TruncateError(error),
                    attemptedAtUtc ?? DateTimeOffset.UtcNow,
                    nextAttemptAtUtc,
                    requireManualReview || (previous?.RequiresManualReview ?? false));
                _failures[id] = next;

                try
                {
                    Directory.CreateDirectory(_failureDirectory);
                    var path = FailureFilePath(id);
                    await StorageIo.WriteAtomicAsync(
                        path,
                        async stream => await JsonSerializer.SerializeAsync(stream, next, JsonOptions, cancellationToken).ConfigureAwait(false),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _lastError = ex.Message;
                }

                return next;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ClearFailureAsync(string id, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                _failures.Remove(id);
                TryDeleteFailureFileUnsafe(id);
            }
            finally
            {
                _gate.Release();
            }
        }

        private void LoadFailuresUnsafe()
        {
            if (!Directory.Exists(_failureDirectory))
            {
                return;
            }

            foreach (var entryId in _live.Keys)
            {
                try
                {
                    var path = FailureFilePath(entryId);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var json = File.ReadAllBytes(path);
                    var state = JsonSerializer.Deserialize<EmergencyCacheFailureState>(json, JsonOptions);
                    if (state is not null)
                    {
                        _failures[entryId] = state;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                }
            }
        }

        private string FailureFilePath(string id)
        {
            StorageIo.EnsureSafeFileName(id);
            return Path.Combine(_failureDirectory, id + ".err.json");
        }

        private void TryDeleteFailureFileUnsafe(string id)
        {
            try
            {
                StorageIo.TryDelete(FailureFilePath(id));
            }
            catch (InvalidDataException)
            {
            }
        }

        public async Task<IReadOnlyList<EmergencyCacheEntry>> ListAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                return _live.Values
                    .OrderBy(entry => entry.SavedAtUtc)
                    .ThenBy(entry => entry.Id, StringComparer.Ordinal)
                    .Select(ToEntry)
                    .ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<CollectSaveRequest?> ReadAsync(string id, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureReadyUnsafe();
                return _live.TryGetValue(id, out var entry) ? entry.Request : null;
            }
            finally
            {
                _gate.Release();
            }
        }

        public EmergencyCacheTierStatus GetStatus()
        {
            _gate.Wait();
            try
            {
                return new EmergencyCacheTierStatus(
                    _tier.Name,
                    _tier.Directory,
                    _tier.IsNetwork,
                    Math.Max(_capacity, _tier.CapacityBytes),
                    _preallocatedBytes,
                    _offset,
                    _live.Count,
                    _initialized && _healthy,
                    _lastError);
            }
            finally
            {
                _gate.Release();
            }
        }

        private void EnsureReadyUnsafe()
        {
            if (!_initialized || !_healthy)
            {
                TryInitializeUnsafe();
            }

            if (!_healthy)
            {
                throw new IOException($"应急缓存层 {_tier.Name} 不可用：{_lastError ?? "预分配或日志打开失败"}");
            }
        }

        private EmergencyCacheEntry ToEntry(LiveEntry entry)
        {
            _failures.TryGetValue(entry.Id, out var failure);
            return new EmergencyCacheEntry(
                entry.Id,
                _tier.Name,
                entry.SavedAtUtc,
                entry.PayloadBytes,
                entry.Sha256,
                entry.Request.Record.SerialNo,
                entry.Request.Record.PalletCode,
                entry.Request.MonthKey,
                entry.Request.Record.StationId,
                entry.Request.ConfirmationDeviceEventId,
                entry.Request.Record.EventIdentity,
                entry.Request,
                FailureAttempts: failure?.Attempts ?? 0,
                LastError: failure?.LastError,
                LastAttemptAtUtc: failure?.LastAttemptAtUtc,
                NextAttemptAtUtc: failure?.NextAttemptAtUtc,
                ReplayManualReviewRequired: failure?.RequiresManualReview ?? false);
        }

        private static string Sanitize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "nosn";
            }

            var invalid = Path.GetInvalidFileNameChars();
            var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
            return new string(chars).Trim() is { Length: > 0 } cleaned
                ? cleaned[..Math.Min(cleaned.Length, 48)]
                : "nosn";
        }

        private sealed record LiveEntry(
            string Id,
            DateTime SavedAtUtc,
            long PayloadBytes,
            string Sha256,
            CollectSaveRequest Request);

        private sealed record EmergencyJournalPayload(
            string Id,
            string Kind,
            DateTime SavedAtUtc,
            CollectSaveRequest? Request);

        private static class RecordKinds
        {
            public const string Request = "request";
            public const string Tombstone = "tombstone";
        }
    }
}
