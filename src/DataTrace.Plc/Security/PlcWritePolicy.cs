using System.Collections.Concurrent;
using System.Text.Json;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Plc.Planning;

namespace DataTrace.Plc.Security;

/// <summary>PLC 响应码允许值：1 为触发，2..11 才是可回写的响应码。</summary>
public static class PlcWriteResultCodes
{
    public static IReadOnlySet<short> All { get; } = new HashSet<short>
    {
        ResultCodes.Success,
        ResultCodes.PlcReadFailed,
        ResultCodes.InvalidPalletCode,
        ResultCodes.DataValidationFailed,
        ResultCodes.DatabaseWriteFailed,
        ResultCodes.InternalError,
        ResultCodes.ProcessAbnormal,
        ResultCodes.FileSourceFailed,
        ResultCodes.ArchiveFailed,
        ResultCodes.QualityRejected
    };

    public static IReadOnlySet<short> ClearToZero { get; } = new HashSet<short> { 0 };

    public static bool IsAllowed(short code) => All.Contains(code);
}

/// <summary>
/// 按连接、工站与用途生成写入策略。真实连接默认先进入记录模式（只审计不拦截），
/// 模拟器默认启用拦截；连接 Extra 中可用 writeMode=readonly/record/enforce 显式切换。
/// </summary>
public static class PlcWritePolicyFactory
{
    public static PlcWriteSafetyPolicy CreatePolicy(
        PlcConnection connection,
        Station? station,
        PlcWritePurpose purpose,
        string connectionFingerprint,
        string? heartbeatAddress = null,
        string? expectedTargetFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var mode = PlcWriteConnectionModeParser.Parse(connection.Extra);
        var readOnly = mode == PlcWriteConnectionMode.ReadOnly;
        var enforcement = readOnly
            ? PlcWriteEnforcementMode.Enforce
            : mode switch
            {
                PlcWriteConnectionMode.RecordOnly => PlcWriteEnforcementMode.RecordOnly,
                PlcWriteConnectionMode.Enforce => PlcWriteEnforcementMode.Enforce,
                _ => connection.Brand == PlcBrand.Simulator
                    ? PlcWriteEnforcementMode.Enforce
                    : PlcWriteEnforcementMode.RecordOnly
            };

        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddAddress(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                addresses.Add(PlcWriteSafetyPolicy.Normalize(value));
            }
        }

        switch (purpose)
        {
            case PlcWritePurpose.ResultConfirmation:
                AddAddress(station?.TriggerAddress);
                break;
            case PlcWritePurpose.ConditionalConfirmation:
                AddAddress(station?.ConfirmationRequestAddress);
                break;
            case PlcWritePurpose.Heartbeat:
                AddAddress(heartbeatAddress ?? connection.Heartbeat?.Address);
                break;
            case PlcWritePurpose.ManualRecovery:
                AddAddress(station?.TriggerAddress);
                AddAddress(station?.ConfirmationRequestAddress);
                break;
        }

        var ackCodes = HandshakeAck.ClearsToZero(connection)
            ? PlcWriteResultCodes.ClearToZero
            : PlcWriteResultCodes.All;
        var constraints = new Dictionary<PlcWritePurpose, PlcWritePurposeConstraint>
        {
            [PlcWritePurpose.ResultConfirmation] = new(
                AllowedWordCounts: new HashSet<int> { 1 },
                AllowedResultCodes: ackCodes),
            [PlcWritePurpose.ConditionalConfirmation] = new(
                AllowedWordCounts: new HashSet<int> { 5 },
                AllowedResultCodes: PlcWriteResultCodes.All,
                RequireEventId: true,
                VerifyEventIdWords: true),
            [PlcWritePurpose.Heartbeat] = new(
                AllowedWordCounts: new HashSet<int> { 1 }),
            [PlcWritePurpose.ManualRecovery] = new(
                AllowedWordCounts: new HashSet<int> { 1, 5 },
                AllowedResultCodes: ackCodes,
                VerifyEventIdWords: true)
        };

        var conditional = station is not null && DeviceEventProtocol.Enabled(station);
        var requireEventId = purpose == PlcWritePurpose.ConditionalConfirmation
                             || (purpose == PlcWritePurpose.ManualRecovery && conditional);

        return new PlcWriteSafetyPolicy(
            WritesAuthorized: !readOnly,
            WriteWhitelist: addresses,
            MaxWordsPerWrite: 16,
            RequireEventIdMatch: requireEventId,
            RequireReadBack: purpose != PlcWritePurpose.Heartbeat,
            RequireSecondConfirmationForHighRisk: false,
            DefaultRange: new PlcWriteRange(0, ushort.MaxValue),
            ExpectedConnectionFingerprint: connectionFingerprint,
            RequireConnectionFingerprint: true,
            ExpectedStationId: station?.Id,
            ExpectedStationCode: station?.Code,
            RequireStationIdentity: station is not null,
            Brand: connection.Brand,
            Enforcement: enforcement,
            PurposeConstraints: constraints,
            ExpectedTargetFingerprint: expectedTargetFingerprint,
            RequireTargetFingerprint: expectedTargetFingerprint is not null);
    }
}

internal enum PlcWriteConnectionMode
{
    Default = 0,
    ReadOnly = 1,
    RecordOnly = 2,
    Enforce = 3
}

internal static class PlcWriteConnectionModeParser
{
    public static PlcWriteConnectionMode Parse(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            return PlcWriteConnectionMode.Default;
        }

        try
        {
            using var document = JsonDocument.Parse(extra);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return PlcWriteConnectionMode.Default;
            }

            var root = document.RootElement;
            if (root.TryGetProperty("readOnly", out var readOnlyValue)
                && readOnlyValue.ValueKind is JsonValueKind.True)
            {
                return PlcWriteConnectionMode.ReadOnly;
            }

            foreach (var flagName in new[] { "writeEnabled", "writesAuthorized" })
            {
                if (root.TryGetProperty(flagName, out var flagValue)
                    && flagValue.ValueKind is JsonValueKind.False)
                {
                    return PlcWriteConnectionMode.ReadOnly;
                }
            }

            foreach (var name in new[] { "writeMode", "writePolicy" })
            {
                if (!root.TryGetProperty(name, out var modeValue) || modeValue.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var text = (modeValue.GetString() ?? "").Trim();
                if (text.Equals("readonly", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("read-only", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("只读", StringComparison.OrdinalIgnoreCase))
                {
                    return PlcWriteConnectionMode.ReadOnly;
                }

                if (text.Equals("record", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("recordonly", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("record-only", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("记录", StringComparison.OrdinalIgnoreCase))
                {
                    return PlcWriteConnectionMode.RecordOnly;
                }

                if (text.Equals("enforce", StringComparison.OrdinalIgnoreCase)
                    || text.Equals("拦截", StringComparison.OrdinalIgnoreCase))
                {
                    return PlcWriteConnectionMode.Enforce;
                }
            }
        }
        catch (JsonException)
        {
            // 历史 Extra 可能是非 JSON 文本：按默认策略处理。
        }

        return PlcWriteConnectionMode.Default;
    }
}

/// <summary>进程内按连接/工站/用途缓存写入守卫，保留跨事件保护与统一审计。</summary>
public sealed class PlcWriteGuardRegistry
{
    private readonly ConcurrentDictionary<string, PlcWriteGuard> _guards = new();
    private readonly PlcWriteAuditLog _audit;

    public PlcWriteGuardRegistry(PlcWriteAuditLog? audit = null)
    {
        _audit = audit ?? new PlcWriteAuditLog(2000);
    }

    public PlcWriteAuditLog Audit => _audit;

    public PlcWriteGuard GetOrCreate(
        PlcConnection connection,
        Station? station,
        PlcWritePurpose purpose,
        string connectionFingerprint,
        string? heartbeatAddress = null,
        string? expectedTargetFingerprint = null)
    {
        var targetFingerprint = expectedTargetFingerprint
                                ?? (station is null ? null : DeviceTargetFingerprint.Of(connection, station));
        var key = $"{connection.Id}|{station?.Id ?? 0}|{purpose}|{connectionFingerprint}|{heartbeatAddress ?? ""}|{targetFingerprint ?? ""}|{connection.Extra ?? ""}";
        return _guards.GetOrAdd(key, _ => new PlcWriteGuard(
            PlcWritePolicyFactory.CreatePolicy(connection, station, purpose, connectionFingerprint, heartbeatAddress, targetFingerprint),
            _audit));
    }

    public IReadOnlyList<PlcWriteAuditEntry> AuditSnapshot() => _audit.Snapshot();
}
