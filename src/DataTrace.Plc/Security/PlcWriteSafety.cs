using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Security;

/// <summary>单个地址允许写入的字值范围。</summary>
public sealed record PlcWriteRange(int MinValue = 0, int MaxValue = ushort.MaxValue)
{
    public bool Contains(int value) => value >= MinValue && value <= MaxValue;
}

/// <summary>
/// PLC 写入安全策略：默认只读；写入必须显式授权并满足地址白名单、范围、
/// 事件号匹配、读回校验与高风险二次确认等约束。
/// </summary>
public sealed record PlcWriteSafetyPolicy(
    bool WritesAuthorized = false,
    IReadOnlySet<string>? WriteWhitelist = null,
    bool AllowAllWhitelistedAreasWhenEmpty = false,
    IReadOnlySet<string>? ReadOnlyAreas = null,
    int MaxWordsPerWrite = 1024,
    bool RequireEventIdMatch = true,
    bool RequireReadBack = true,
    bool AllowCrossEventWrite = false,
    bool RequireSecondConfirmationForHighRisk = true,
    IReadOnlySet<string>? HighRiskAddresses = null,
    IReadOnlyDictionary<string, PlcWriteRange>? RangesByAddress = null,
    PlcWriteRange? DefaultRange = null)
{
    public static PlcWriteSafetyPolicy ReadOnly { get; } = new();

    public static PlcWriteSafetyPolicy CreateAuthorized(
        IEnumerable<string> whitelist,
        IEnumerable<string>? highRisk = null,
        IEnumerable<string>? readOnlyAreas = null)
        => new(
            WritesAuthorized: true,
            WriteWhitelist: new HashSet<string>(whitelist.Select(Normalize), StringComparer.OrdinalIgnoreCase),
            HighRiskAddresses: highRisk is null
                ? null
                : new HashSet<string>(highRisk.Select(Normalize), StringComparer.OrdinalIgnoreCase),
            ReadOnlyAreas: readOnlyAreas is null
                ? null
                : new HashSet<string>(readOnlyAreas, StringComparer.OrdinalIgnoreCase));

    public bool IsWhitelisted(string normalizedAddress)
    {
        if (WriteWhitelist is null || WriteWhitelist.Count == 0)
        {
            return AllowAllWhitelistedAreasWhenEmpty;
        }

        foreach (var entry in WriteWhitelist)
        {
            var pattern = Normalize(entry);
            if (pattern.EndsWith('*'))
            {
                if (normalizedAddress.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(pattern, normalizedAddress, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsHighRisk(string normalizedAddress)
        => HighRiskAddresses is not null && HighRiskAddresses.Contains(normalizedAddress);

    public bool IsReadOnlyArea(string area)
        => ReadOnlyAreas is not null && ReadOnlyAreas.Contains(area);

    public PlcWriteRange RangeFor(string normalizedAddress)
    {
        if (RangesByAddress is not null)
        {
            foreach (var pair in RangesByAddress)
            {
                if (string.Equals(Normalize(pair.Key), normalizedAddress, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return DefaultRange ?? new PlcWriteRange();
    }

    internal static string Normalize(string address)
        => (address ?? "").Replace(" ", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
}

public sealed record PlcWriteRequest(
    string Actor,
    string ConnectionName,
    string Address,
    IReadOnlyList<ushort> Words,
    long? EventId = null,
    bool SecondConfirmed = false,
    bool IsHighRiskWrite = false,
    string? Reason = null,
    string? RecordKey = null);

public sealed record PlcWriteValidationResult(
    bool Allowed,
    IReadOnlyList<string> Violations,
    bool RequiresSecondConfirmation,
    bool IsHighRisk)
{
    public string? FirstViolation => Violations.Count == 0 ? null : Violations[0];
}

public sealed record PlcWriteAuditEntry(
    DateTime AtUtc,
    string Actor,
    string ConnectionName,
    string Address,
    int WordCount,
    long? EventId,
    string? RecordKey,
    bool Succeeded,
    bool HighRisk,
    bool SecondConfirmed,
    bool ReadBackOk,
    string? FailureReason,
    string? Reason);

/// <summary>写入审计日志（有界内存）：每次允许/拒绝的写入都留下可追溯记录。</summary>
public sealed class PlcWriteAuditLog
{
    private readonly Queue<PlcWriteAuditEntry> _entries = new();
    private readonly object _gate = new();
    private readonly int _capacity;

    public PlcWriteAuditLog(int capacity = 1000)
    {
        _capacity = Math.Max(1, capacity);
    }

    public void Add(PlcWriteAuditEntry entry)
    {
        lock (_gate)
        {
            if (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }
    }

    public IReadOnlyList<PlcWriteAuditEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }
}

public sealed record PlcWriteExecutionResult(
    bool Executed,
    bool Success,
    bool ReadBackVerified,
    PlcWriteValidationResult Validation,
    string? Error,
    PlcWriteAuditEntry AuditEntry);

/// <summary>PLC 写入守卫：统一集中所有写入前校验和跨事件重写防护。</summary>
public sealed class PlcWriteGuard
{
    private readonly PlcWriteSafetyPolicy _policy;
    private readonly PlcWriteAuditLog _audit;
    private readonly object _gate = new();
    private readonly Dictionary<long, HashSet<string>> _writtenByEvent = [];
    private long? _lastWrittenEventId;

    public PlcWriteGuard(PlcWriteSafetyPolicy policy, PlcWriteAuditLog? audit = null)
    {
        _policy = policy;
        _audit = audit ?? new PlcWriteAuditLog();
    }

    public PlcWriteSafetyPolicy Policy => _policy;

    public PlcWriteAuditLog Audit => _audit;

    public PlcWriteValidationResult Validate(PlcWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var violations = new List<string>();
        var normalized = PlcWriteSafetyPolicy.Normalize(request.Address);
        if (string.IsNullOrWhiteSpace(request.Actor))
        {
            violations.Add("写入操作人不能为空");
        }

        if (!_policy.WritesAuthorized)
        {
            violations.Add("当前配置未授权 PLC 写入，仅开放读测试");
        }

        if (string.IsNullOrWhiteSpace(normalized))
        {
            violations.Add("写入地址不能为空");
        }
        else if (!_policy.IsWhitelisted(normalized))
        {
            violations.Add($"写入地址 {normalized} 不在白名单内");
        }

        if (!string.IsNullOrWhiteSpace(normalized) && _policy.IsReadOnlyArea(ExtractArea(normalized)))
        {
            violations.Add($"地址 {normalized} 属于只读区域，禁止写入");
        }

        if (request.Words.Count == 0)
        {
            violations.Add("写入数据不能为空");
        }

        if (request.Words.Count > _policy.MaxWordsPerWrite)
        {
            violations.Add($"单次写入 {request.Words.Count} 字超过上限 {_policy.MaxWordsPerWrite}");
        }

        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var range = _policy.RangeFor(normalized);
            for (var i = 0; i < request.Words.Count; i++)
            {
                if (!range.Contains(request.Words[i]))
                {
                    violations.Add($"第 {i} 个字值 {request.Words[i]} 超出允许范围 {range.MinValue}..{range.MaxValue}");
                    break;
                }
            }
        }

        if (_policy.RequireEventIdMatch)
        {
            if (request.EventId is null or <= 0)
            {
                violations.Add("写入必须携带有效事件号");
            }
            else if (!_policy.AllowCrossEventWrite)
            {
                lock (_gate)
                {
                    if (_lastWrittenEventId is { } last && request.EventId < last)
                    {
                        violations.Add($"事件号 {request.EventId} 早于最后写入事件 {last}，拒绝跨事件重写");
                    }
                    else if (_writtenByEvent.TryGetValue(request.EventId.Value, out var written)
                             && written.Contains(normalized))
                    {
                        violations.Add($"事件号 {request.EventId} 已写入地址 {normalized}，禁止跨事件重复重写");
                    }
                }
            }
        }

        var highRisk = request.IsHighRiskWrite
                       || (_policy.HighRiskAddresses is not null && _policy.IsHighRisk(normalized));
        var needsConfirm = highRisk
                           && _policy.RequireSecondConfirmationForHighRisk
                           && !request.SecondConfirmed;
        if (needsConfirm)
        {
            violations.Add("高风险写入必须完成二次确认");
        }

        return new PlcWriteValidationResult(violations.Count == 0, violations, needsConfirm, highRisk);
    }

    /// <summary>写入成功后登记事件号与地址，后续同事件同地址重复写入按跨事件/重复保护拦截。</summary>
    internal void RecordAllow(PlcWriteRequest request)
    {
        if (request.EventId is null)
        {
            return;
        }

        lock (_gate)
        {
            if (request.EventId is { } eventId)
            {
                if (_lastWrittenEventId is null || eventId > _lastWrittenEventId)
                {
                    _lastWrittenEventId = eventId;
                }

                if (!_policy.AllowCrossEventWrite)
                {
                    if (!_writtenByEvent.TryGetValue(eventId, out var addresses))
                    {
                        addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        _writtenByEvent[eventId] = addresses;
                    }

                    addresses.Add(PlcWriteSafetyPolicy.Normalize(request.Address));
                }
            }
        }
    }

    /// <summary>测试与恢复用：重置跨事件保护状态。</summary>
    public void ResetEventState()
    {
        lock (_gate)
        {
            _writtenByEvent.Clear();
            _lastWrittenEventId = null;
        }
    }

    private static string ExtractArea(string normalizedAddress)
    {
        var index = 0;
        while (index < normalizedAddress.Length && (char.IsLetter(normalizedAddress[index]) || normalizedAddress[index] == '_'))
        {
            index++;
        }

        return index == 0 ? normalizedAddress : normalizedAddress[..index];
    }
}

/// <summary>
/// PLC 写入执行器：校验 → 写入前状态检查 → 写入 → 读回核对 → 写审计。
/// 任何一步失败都保留审计并阻止后续步骤，高风险写入未二次确认时绝不触碰设备。
/// </summary>
public sealed class PlcWriteExecutor(PlcWriteGuard guard)
{
    public async Task<PlcWriteExecutionResult> ExecuteAsync(
        PlcWriteRequest request,
        Func<CancellationToken, Task> write,
        Func<CancellationToken, Task<ushort[]>>? readBack = null,
        Func<CancellationToken, Task<bool>>? stateCheck = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(write);
        var validation = guard.Validate(request);
        if (!validation.Allowed)
        {
            var rejected = Entry(request, validation, succeeded: false, readBackOk: false, validation.FirstViolation);
            guard.Audit.Add(rejected);
            return new PlcWriteExecutionResult(false, false, false, validation, validation.FirstViolation, rejected);
        }

        string? error = null;
        var executed = false;
        var readBackOk = !guard.Policy.RequireReadBack;
        try
        {
            if (stateCheck is not null)
            {
                var stateOk = await stateCheck(cancellationToken).ConfigureAwait(false);
                if (!stateOk)
                {
                    error = "写入前状态检查未通过";
                    var blocked = Entry(request, validation, false, false, error);
                    guard.Audit.Add(blocked);
                    return new PlcWriteExecutionResult(false, false, false, validation, error, blocked);
                }
            }

            await write(cancellationToken).ConfigureAwait(false);
            executed = true;

            if (guard.Policy.RequireReadBack)
            {
                if (readBack is null)
                {
                    error = "策略要求读回校验，但未提供读回实现";
                    readBackOk = false;
                }
                else
                {
                    var actual = await readBack(cancellationToken).ConfigureAwait(false);
                    readBackOk = actual.Length >= request.Words.Count
                                 && request.Words.Select((w, i) => actual[i] == w).All(equal => equal);
                    if (!readBackOk)
                    {
                        error = "写入后读回值与写入值不一致";
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
            readBackOk = false;
        }

        var succeeded = executed && error is null;
        if (succeeded)
        {
            guard.RecordAllow(request);
        }

        var entry = Entry(request, validation, succeeded, readBackOk, error);
        guard.Audit.Add(entry);
        return new PlcWriteExecutionResult(executed, succeeded, readBackOk, validation, error, entry);
    }

    private static PlcWriteAuditEntry Entry(
        PlcWriteRequest request,
        PlcWriteValidationResult validation,
        bool succeeded,
        bool readBackOk,
        string? error)
        => new(
            DateTime.UtcNow,
            request.Actor,
            request.ConnectionName,
            PlcWriteSafetyPolicy.Normalize(request.Address),
            request.Words.Count,
            request.EventId,
            request.RecordKey,
            succeeded,
            validation.IsHighRisk,
            request.SecondConfirmed,
            readBackOk,
            error,
            request.Reason);
}

/// <summary>写入结果分类：用于上层区分被策略拒绝、设备写入失败与读回不一致。</summary>
public enum PlcWriteFailureKind
{
    None = 0,
    PolicyRejected = 1,
    StateCheckFailed = 2,
    DeviceWriteFailed = 3,
    ReadBackMismatch = 4
}
