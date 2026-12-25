using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Mes;

/// <summary>
/// 入队时冻结的完整 MES 接口配置快照：历史积压消息的发送对象、回执解析模式/字段映射、成功状态码、
/// 异步回查地址、协议版本、超时与重试策略全部取自本快照，不随后续系统设置变更而漂移。
/// </summary>
public sealed record MesInterfaceConfigSnapshot
{
    public const int CurrentSnapshotVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public int SnapshotVersion { get; init; } = CurrentSnapshotVersion;
    public int? ConfigVersion { get; init; }
    public string? Endpoint { get; init; }
    public MesReceiptMode ReceiptMode { get; init; }
    public MesReceiptMapping ReceiptMapping { get; init; } = MesReceiptMapping.Legacy;
    public string? QueryEndpoint { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
    public int AcceptedTimeoutMinutes { get; init; } = 30;
    public int MaxAttempts { get; init; } = SystemDefaults.MesOutboxMaxAttempts;
    public int MaxMessageAgeHours { get; init; } = SystemDefaults.MesOutboxMaxAgeHours;
    public int BaseDelaySeconds { get; init; } = 2;
    public int BackoffCapSeconds { get; init; } = SystemDefaults.MesOutboxBackoffCapSeconds;
    public string InterfaceVersion { get; init; } = MesContractVersions.InterfaceVersion;
    public string MessageSchemaVersion { get; init; } = MesContractVersions.DataSchemaVersion;
    public string? HmacSecret { get; init; }
    public string HmacHeaderName { get; init; } = MesRequestSigner.DefaultSignatureHeader;
    public bool EnforceBusinessOrder { get; init; } = true;

    /// <summary>回执解析实际使用的映射：模式以 <see cref="ReceiptMode"/> 为准，字段缺省时回退默认值。</summary>
    public MesReceiptMapping EffectiveMapping
        => (ReceiptMapping ?? MesReceiptMapping.Legacy) with { Mode = ReceiptMode };

    public static MesInterfaceConfigSnapshot From(SystemSettings settings, int? configVersion = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new MesInterfaceConfigSnapshot
        {
            SnapshotVersion = CurrentSnapshotVersion,
            ConfigVersion = configVersion,
            Endpoint = string.IsNullOrWhiteSpace(settings.MesEndpoint) ? null : settings.MesEndpoint.Trim(),
            ReceiptMode = settings.MesReceiptMode,
            ReceiptMapping = MesReceiptMapping.From(settings),
            QueryEndpoint = string.IsNullOrWhiteSpace(settings.MesQueryEndpoint) ? null : settings.MesQueryEndpoint.Trim(),
            TimeoutSeconds = Math.Max(1, settings.MesTimeoutSeconds),
            AcceptedTimeoutMinutes = Math.Max(1, settings.MesAcceptedTimeoutMinutes),
            MaxAttempts = SystemDefaults.MesOutboxMaxAttempts,
            MaxMessageAgeHours = SystemDefaults.MesOutboxMaxAgeHours,
            BackoffCapSeconds = SystemDefaults.MesOutboxBackoffCapSeconds,
            InterfaceVersion = MesContractVersions.InterfaceVersion,
            MessageSchemaVersion = MesContractVersions.DataSchemaVersion
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static MesInterfaceConfigSnapshot? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MesInterfaceConfigSnapshot>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>MES 接口配置变更对当前积压消息的影响评估。</summary>
public sealed record MesInterfaceChangeImpact(
    bool Changed,
    IReadOnlyList<string> ChangedItems,
    int OpenBacklogCount,
    int BoundBacklogCount,
    int UnboundBacklogCount,
    string Summary)
{
    public static MesInterfaceChangeImpact None { get; } = new(false, [], 0, 0, 0, "");

    public static MesInterfaceChangeImpact Evaluate(
        SystemSettings before,
        SystemSettings after,
        MesOutboxSnapshot? status)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changed = DescribeChangedItems(before, after);
        if (changed.Count == 0)
        {
            return None;
        }

        var open = Math.Max(0, status?.OpenBacklogCount ?? 0);
        var unbound = Math.Clamp(status?.UnboundBacklogCount ?? 0, 0, open);
        var bound = Math.Max(0, open - unbound);
        var builder = new StringBuilder();
        builder.Append("检测到 MES 接口配置变更：").Append(string.Join("、", changed)).Append("。\n");
        if (open == 0)
        {
            builder.Append("当前没有未完成的 MES 消息，新配置仅对之后入队的消息生效。");
        }
        else
        {
            builder.Append($"当前有 {open} 条未完成 MES 消息");
            var breakdown = new List<string>();
            if (status is not null)
            {
                if (status.PendingCount > 0) breakdown.Add($"待推送 {status.PendingCount}");
                if (status.SendingCount > 0) breakdown.Add($"发送中 {status.SendingCount}");
                if (status.RetryWaitingCount > 0) breakdown.Add($"退避重试 {status.RetryWaitingCount}");
                if (status.AcceptedCount > 0) breakdown.Add($"已受理待回执 {status.AcceptedCount}");
                if (status.ManualReviewCount > 0) breakdown.Add($"待人工核对 {status.ManualReviewCount}");
            }

            if (breakdown.Count > 0)
            {
                builder.Append($"（{string.Join("、", breakdown)}）");
            }

            builder.Append("：\n");
            if (bound > 0)
            {
                builder.Append($"- {bound} 条已锁定各自入队时的完整接口配置（目标地址、回执解析模式与字段映射、成功状态码、回查地址、协议版本、超时与重试策略），保存后仍按原协议投递与回执确认；\n");
            }

            if (unbound > 0)
            {
                builder.Append($"- {unbound} 条为旧版本消息（未锁定完整接口配置），将回退使用新配置，存在协议错配风险，建议先投递完成或人工处理；\n");
            }

            builder.Append("新配置仅对之后入队的消息生效。");
        }

        return new MesInterfaceChangeImpact(true, changed, open, bound, unbound, builder.ToString());
    }

    private static List<string> DescribeChangedItems(SystemSettings before, SystemSettings after)
    {
        var items = new List<string>();
        if (before.MesEnabled != after.MesEnabled)
        {
            items.Add(after.MesEnabled ? "MES 推送开关（启用）" : "MES 推送开关（停用）");
        }

        if (!Same(before.MesEndpoint, after.MesEndpoint))
        {
            items.Add("目标地址");
        }

        if (before.MesReceiptMode != after.MesReceiptMode)
        {
            items.Add("回执解析模式");
        }

        if (!Same(before.MesSuccessField, after.MesSuccessField)
            || !Same(before.MesBusinessCodeField, after.MesBusinessCodeField)
            || !Same(before.MesReceiptNoField, after.MesReceiptNoField)
            || !Same(before.MesErrorMessageField, after.MesErrorMessageField)
            || !Same(before.MesRetryableField, after.MesRetryableField))
        {
            items.Add("回执字段映射");
        }

        if (!Same(before.MesSuccessValues, after.MesSuccessValues)
            || !Same(before.MesAcceptedValues, after.MesAcceptedValues))
        {
            items.Add("成功/受理状态码集合");
        }

        if (!Same(before.MesQueryEndpoint, after.MesQueryEndpoint))
        {
            items.Add("异步回查地址");
        }

        if (before.MesTimeoutSeconds != after.MesTimeoutSeconds)
        {
            items.Add("请求超时");
        }

        if (before.MesAcceptedTimeoutMinutes != after.MesAcceptedTimeoutMinutes)
        {
            items.Add("已受理超时");
        }

        return items;
    }

    private static bool Same(string? left, string? right)
        => string.Equals((left ?? "").Trim(), (right ?? "").Trim(), StringComparison.Ordinal);
}
