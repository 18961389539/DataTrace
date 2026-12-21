using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;

namespace DataTrace.Plc.Security;

/// <summary>四类 PLC 写入用途：所有写入入口都通过同一份请求与策略校验。</summary>
public enum PlcWritePurpose
{
    /// <summary>旧设备触发字结果确认（单字响应码 + 读回）。</summary>
    ResultConfirmation = 0,
    /// <summary>条件事件确认（5 字请求块 + 持久回执核对）。</summary>
    ConditionalConfirmation = 1,
    /// <summary>周期心跳（单字维护流量）。</summary>
    Heartbeat = 2,
    /// <summary>人工核对后的人工恢复写入。</summary>
    ManualRecovery = 3
}

public static class PlcWritePurposeText
{
    public static string Describe(PlcWritePurpose purpose) => purpose switch
    {
        PlcWritePurpose.ResultConfirmation => "结果确认",
        PlcWritePurpose.ConditionalConfirmation => "条件确认",
        PlcWritePurpose.Heartbeat => "心跳",
        PlcWritePurpose.ManualRecovery => "人工恢复",
        _ => $"未知用途 {(int)purpose}"
    };
}

/// <summary>拦截策略：真实连接默认先记录不拦截，模拟器与显式配置才启用拦截。</summary>
public enum PlcWriteEnforcementMode
{
    Enforce = 0,
    RecordOnly = 1
}

/// <summary>按写入用途约束长度、允许值、事件号与地址。</summary>
public sealed record PlcWritePurposeConstraint(
    IReadOnlySet<int>? AllowedWordCounts = null,
    IReadOnlySet<short>? AllowedResultCodes = null,
    bool RequireEventId = false,
    bool VerifyEventIdWords = false);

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
    PlcWriteRange? DefaultRange = null,
    string? ExpectedConnectionFingerprint = null,
    bool RequireConnectionFingerprint = false,
    int? ExpectedStationId = null,
    string? ExpectedStationCode = null,
    bool RequireStationIdentity = false,
    PlcBrand? Brand = null,
    PlcWriteEnforcementMode Enforcement = PlcWriteEnforcementMode.Enforce,
    IReadOnlyDictionary<PlcWritePurpose, PlcWritePurposeConstraint>? PurposeConstraints = null,
    string? ExpectedTargetFingerprint = null,
    bool RequireTargetFingerprint = false)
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
    string? RecordKey = null,
    PlcWritePurpose Purpose = PlcWritePurpose.ResultConfirmation,
    string? ConnectionFingerprint = null,
    int? StationId = null,
    string? StationCode = null,
    PlcBrand? Brand = null,
    string? TargetFingerprint = null);

public sealed record PlcWriteValidationResult(
    bool Allowed,
    IReadOnlyList<string> Violations,
    bool RequiresSecondConfirmation,
    bool IsHighRisk,
    PlcWriteEnforcementMode Enforcement = PlcWriteEnforcementMode.Enforce,
    bool WouldReject = false)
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
    string? Reason,
    PlcWritePurpose Purpose = PlcWritePurpose.ResultConfirmation,
    string? ConnectionFingerprint = null,
    int? StationId = null,
    string? StationCode = null,
    PlcWriteEnforcementMode Enforcement = PlcWriteEnforcementMode.Enforce,
    IReadOnlyList<string>? Violations = null)
{
    public string? FirstViolation => Violations is { Count: > 0 } ? Violations[0] : FailureReason;
}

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
    PlcWriteAuditEntry AuditEntry,
    IReadOnlyList<ushort>? ReadBackWords = null,
    bool WriteAttempted = false);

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
        var purposeText = PlcWritePurposeText.Describe(request.Purpose);
        if (!Enum.IsDefined(request.Purpose))
        {
            violations.Add($"未知写入用途 {(int)request.Purpose}");
        }

        if (string.IsNullOrWhiteSpace(request.Actor))
        {
            violations.Add("写入操作人不能为空");
        }

        if (!_policy.WritesAuthorized)
        {
            violations.Add("当前配置未授权 PLC 写入（只读连接），仅开放读测试");
        }

        if (_policy.RequireConnectionFingerprint || !string.IsNullOrWhiteSpace(_policy.ExpectedConnectionFingerprint))
        {
            if (string.IsNullOrWhiteSpace(request.ConnectionFingerprint))
            {
                violations.Add("写入请求缺少连接指纹");
            }
            else if (!string.IsNullOrWhiteSpace(_policy.ExpectedConnectionFingerprint)
                     && !string.Equals(_policy.ExpectedConnectionFingerprint, request.ConnectionFingerprint, StringComparison.Ordinal))
            {
                violations.Add($"连接指纹不一致（PLC 指向可能已变化）：期望 {ShortFingerprint(_policy.ExpectedConnectionFingerprint)}，实际 {ShortFingerprint(request.ConnectionFingerprint)}");
            }
        }

        if (_policy.RequireTargetFingerprint || !string.IsNullOrWhiteSpace(_policy.ExpectedTargetFingerprint))
        {
            if (string.IsNullOrWhiteSpace(request.TargetFingerprint))
            {
                violations.Add("写入请求缺少工站目标指纹");
            }
            else if (!string.IsNullOrWhiteSpace(_policy.ExpectedTargetFingerprint)
                     && !string.Equals(_policy.ExpectedTargetFingerprint, request.TargetFingerprint, StringComparison.Ordinal))
            {
                violations.Add($"工站目标指纹不一致（PLC 指向/站点配置可能已变化）：期望 {ShortFingerprint(_policy.ExpectedTargetFingerprint)}，实际 {ShortFingerprint(request.TargetFingerprint)}");
            }
        }

        if (_policy.RequireStationIdentity || _policy.ExpectedStationId is not null || !string.IsNullOrWhiteSpace(_policy.ExpectedStationCode))
        {
            if (request.StationId is null or <= 0)
            {
                violations.Add("写入请求缺少站点 ID");
            }
            else if (_policy.ExpectedStationId is { } expectedStationId && request.StationId != expectedStationId)
            {
                violations.Add($"站点 ID 不一致：期望 {expectedStationId}，实际 {request.StationId}");
            }

            if (string.IsNullOrWhiteSpace(request.StationCode))
            {
                violations.Add("写入请求缺少站点编码");
            }
            else if (!string.IsNullOrWhiteSpace(_policy.ExpectedStationCode)
                     && !string.Equals(_policy.ExpectedStationCode, request.StationCode, StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"站点编码不一致：期望 {_policy.ExpectedStationCode}，实际 {request.StationCode}");
            }
        }

        if (string.IsNullOrWhiteSpace(normalized))
        {
            violations.Add("写入地址不能为空");
        }
        else
        {
            if (!_policy.IsWhitelisted(normalized))
            {
                violations.Add($"写入地址 {normalized} 不在白名单内");
            }

            if (_policy.IsReadOnlyArea(ExtractArea(normalized)))
            {
                violations.Add($"地址 {normalized} 属于只读区域，禁止写入");
            }

            if ((request.Brand ?? _policy.Brand) is { } brand
                && !PlcAddressValidator.TryValidate(brand, request.Address, out var parsed, out var addressError))
            {
                violations.Add($"写入地址无效（{brand}）：{addressError}");
            }
            else if ((request.Brand ?? _policy.Brand) is { } checkedBrand
                     && PlcAddressValidator.TryValidate(checkedBrand, request.Address, out var checkedAddress, out _)
                     && checkedAddress.IsBit)
            {
                violations.Add($"写入地址 {normalized} 是位地址，四类写入用途只允许字地址");
            }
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

        if (_policy.PurposeConstraints is not null
            && _policy.PurposeConstraints.TryGetValue(request.Purpose, out var constraint))
        {
            ValidatePurposeConstraint(request, constraint, purposeText, violations);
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

        var wouldReject = violations.Count > 0;
        // 记录模式只对已授权策略放行并留下“本应拒绝”的审计；只读连接始终拦截。
        var allowed = !wouldReject || (_policy.Enforcement == PlcWriteEnforcementMode.RecordOnly && _policy.WritesAuthorized);
        return new PlcWriteValidationResult(allowed, violations, needsConfirm, highRisk, _policy.Enforcement, wouldReject);
    }

    private static void ValidatePurposeConstraint(
        PlcWriteRequest request,
        PlcWritePurposeConstraint constraint,
        string purposeText,
        List<string> violations)
    {
        if (constraint.AllowedWordCounts is { Count: > 0 }
            && !constraint.AllowedWordCounts.Contains(request.Words.Count))
        {
            violations.Add($"写入用途 {purposeText} 要求长度 {string.Join("/", constraint.AllowedWordCounts.OrderBy(x => x))} 字，实际 {request.Words.Count} 字");
        }

        if (constraint.AllowedResultCodes is { Count: > 0 } && request.Words.Count > 0)
        {
            var last = unchecked((short)request.Words[^1]);
            if (!constraint.AllowedResultCodes.Contains(last))
            {
                violations.Add($"写入用途 {purposeText} 的结果码 {last} 不在允许值内（允许 {string.Join(",", constraint.AllowedResultCodes.OrderBy(x => x))}）");
            }
        }

        var verifyWords = constraint.VerifyEventIdWords && request.Words.Count >= 4;
        if (constraint.RequireEventId || verifyWords)
        {
            if (request.EventId is null or <= 0)
            {
                violations.Add($"写入用途 {purposeText} 必须携带有效事件号");
            }
            else if (verifyWords)
            {
                try
                {
                    var encoded = DeviceEventProtocol.DecodeIdentity(request.Words);
                    if (encoded != request.EventId)
                    {
                        violations.Add($"写入用途 {purposeText} 的请求块事件号 {encoded} 与写入事件号 {request.EventId} 不一致");
                    }
                }
                catch (PlcDriverException ex)
                {
                    violations.Add($"写入用途 {purposeText} 的请求块事件号无效：{ex.Message}");
                }
            }
        }
    }

    private static string ShortFingerprint(string value)
        => value.Length <= 12 ? value : value[..12];

    private static PlcWriteAuditEntry Entry(
        PlcWriteRequest request,
        PlcWriteValidationResult validation,
        bool executed,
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
            request.Reason,
            request.Purpose,
            request.ConnectionFingerprint,
            request.StationId,
            request.StationCode,
            validation.Enforcement,
            validation.Violations);

    /// <summary>统一记录一次写入结果（含被拒绝、超时与回执不一致），供所有写入口复用。</summary>
    public PlcWriteAuditEntry RecordOutcome(
        PlcWriteRequest request,
        PlcWriteValidationResult validation,
        bool executed,
        bool succeeded,
        bool readBackOk,
        string? error,
        bool recordWritten = false)
    {
        if (recordWritten)
        {
            RecordAllow(request);
        }

        var entry = Entry(request, validation, executed, succeeded, readBackOk, error);
        _audit.Add(entry);
        return entry;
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
            var rejectedError = validation.FirstViolation ?? "写入被策略拒绝";
            var rejected = guard.RecordOutcome(request, validation, executed: false, succeeded: false, readBackOk: false, error: rejectedError);
            return new PlcWriteExecutionResult(false, false, false, validation, rejectedError, rejected);
        }

        string? error = null;
        var executed = false;
        var writeAttempted = false;
        var readBackOk = !guard.Policy.RequireReadBack;
        IReadOnlyList<ushort>? readBackWords = null;
        try
        {
            if (stateCheck is not null)
            {
                var stateOk = await stateCheck(cancellationToken).ConfigureAwait(false);
                if (!stateOk)
                {
                    error = "写入前状态检查未通过";
                    var blocked = guard.RecordOutcome(request, validation, executed: false, succeeded: false, readBackOk: false, error: error);
                    return new PlcWriteExecutionResult(false, false, false, validation, error, blocked);
                }
            }

            writeAttempted = true;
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
                    readBackWords = actual;
                    readBackOk = actual.Length >= request.Words.Count
                                 && request.Words.Select((w, i) => actual[i] == w).All(equal => equal);
                    if (!readBackOk)
                    {
                        error = $"写入后读回值与写入值不一致：请求={DeviceEventProtocol.DescribeWords(request.Words)}，读回={DeviceEventProtocol.DescribeWords(actual)}";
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
        var entry = guard.RecordOutcome(request, validation, executed, succeeded, readBackOk, error, recordWritten: succeeded);
        return new PlcWriteExecutionResult(executed, succeeded, readBackOk, validation, error, entry, readBackWords, writeAttempted);
    }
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
