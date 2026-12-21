using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 系统设置页上能改的字段。数值用可空承接：输入框被清空时是 null，
/// 不能让控件把「保留年数」悄悄夹成下限后再保存。
/// </summary>
public sealed class SettingsEdit
{
    public int? ScanIntervalMs { get; set; }
    public int? WriteRetryCount { get; set; }
    public int? WriteRetryDelayMs { get; set; }
    public int? RetentionYears { get; set; }
    public int? AuditRetentionYears { get; set; }
    public int? MesTimeoutSeconds { get; set; }
    public int? MesAcceptedTimeoutMinutes { get; set; } = 30;
    public int? ShiftStartHour { get; set; }
    public int? ShiftLengthHours { get; set; }
    public bool CollectEnabled { get; set; }
    public bool MesEnabled { get; set; }
    public string? MesEndpoint { get; set; }
    public string? AlarmWebhookUrl { get; set; }
    public string? BusinessTimeZoneId { get; set; }
    public MesReceiptMode MesReceiptMode { get; set; }
    public string? MesSuccessField { get; set; } = "success";
    public string? MesBusinessCodeField { get; set; } = "code";
    public string? MesReceiptNoField { get; set; } = "receiptNo";
    public string? MesErrorMessageField { get; set; } = "message";
    public string? MesRetryableField { get; set; } = "retryable";
    public string? MesSuccessValues { get; set; } = "true,0,OK,SUCCESS";
    public string? MesAcceptedValues { get; set; } = "202,ACCEPTED,PENDING,PROCESSING";
    public string? MesQueryEndpoint { get; set; }

    public SettingsEdit Clone() => (SettingsEdit)MemberwiseClone();

    public bool DiffersFrom(SettingsEdit other)
        => ScanIntervalMs != other.ScanIntervalMs
           || WriteRetryCount != other.WriteRetryCount
           || WriteRetryDelayMs != other.WriteRetryDelayMs
           || RetentionYears != other.RetentionYears
           || AuditRetentionYears != other.AuditRetentionYears
           || MesTimeoutSeconds != other.MesTimeoutSeconds
           || MesAcceptedTimeoutMinutes != other.MesAcceptedTimeoutMinutes
           || ShiftStartHour != other.ShiftStartHour
           || ShiftLengthHours != other.ShiftLengthHours
           || CollectEnabled != other.CollectEnabled
           || MesEnabled != other.MesEnabled
           || !string.Equals(MesEndpoint ?? "", other.MesEndpoint ?? "", StringComparison.Ordinal)
           || !string.Equals(AlarmWebhookUrl ?? "", other.AlarmWebhookUrl ?? "", StringComparison.Ordinal)
           || !string.Equals(BusinessTimeZoneId ?? "", other.BusinessTimeZoneId ?? "", StringComparison.Ordinal)
           || MesReceiptMode != other.MesReceiptMode
           || !string.Equals(MesSuccessField ?? "", other.MesSuccessField ?? "", StringComparison.Ordinal)
           || !string.Equals(MesBusinessCodeField ?? "", other.MesBusinessCodeField ?? "", StringComparison.Ordinal)
           || !string.Equals(MesReceiptNoField ?? "", other.MesReceiptNoField ?? "", StringComparison.Ordinal)
           || !string.Equals(MesErrorMessageField ?? "", other.MesErrorMessageField ?? "", StringComparison.Ordinal)
           || !string.Equals(MesRetryableField ?? "", other.MesRetryableField ?? "", StringComparison.Ordinal)
           || !string.Equals(MesSuccessValues ?? "", other.MesSuccessValues ?? "", StringComparison.Ordinal)
           || !string.Equals(MesAcceptedValues ?? "", other.MesAcceptedValues ?? "", StringComparison.Ordinal)
           || !string.Equals(MesQueryEndpoint ?? "", other.MesQueryEndpoint ?? "", StringComparison.Ordinal);

    public static SettingsEdit From(SystemSettings settings) => new()
    {
        ScanIntervalMs = settings.ScanIntervalMs,
        WriteRetryCount = settings.WriteRetryCount,
        WriteRetryDelayMs = settings.WriteRetryDelayMs,
        RetentionYears = settings.RetentionYears,
        AuditRetentionYears = settings.AuditRetentionYears,
        MesTimeoutSeconds = settings.MesTimeoutSeconds,
        MesAcceptedTimeoutMinutes = settings.MesAcceptedTimeoutMinutes,
        ShiftStartHour = settings.ShiftStartHour,
        ShiftLengthHours = settings.ShiftLengthHours,
        CollectEnabled = settings.CollectEnabled,
        MesEnabled = settings.MesEnabled,
        MesEndpoint = settings.MesEndpoint,
        AlarmWebhookUrl = settings.AlarmWebhookUrl,
        BusinessTimeZoneId = settings.BusinessTimeZoneId,
        MesReceiptMode = settings.MesReceiptMode,
        MesSuccessField = settings.MesSuccessField,
        MesBusinessCodeField = settings.MesBusinessCodeField,
        MesReceiptNoField = settings.MesReceiptNoField,
        MesErrorMessageField = settings.MesErrorMessageField,
        MesRetryableField = settings.MesRetryableField,
        MesSuccessValues = settings.MesSuccessValues,
        MesAcceptedValues = settings.MesAcceptedValues,
        MesQueryEndpoint = settings.MesQueryEndpoint
    };
}

/// <summary>
/// 保存设置：只把这一页相对载入时改过的字段打到库里的最新一行上。
/// 整行覆盖会把另一会话刚保存的字段回滚。
/// </summary>
public static class SettingsEditRules
{
    public static string? UrlError(SettingsEdit edit)
        => MesEndpointError(edit) ?? AlarmWebhookUrlError(edit) ?? MesReceiptMappingError(edit);

    public static string? MesEndpointError(SettingsEdit edit)
    {
        if (edit.MesEnabled && !IsHttpUrl(edit.MesEndpoint))
        {
            return "已启用 MES 推送，但地址不是合法的 http(s) 地址";
        }

        return null;
    }

    public static string? AlarmWebhookUrlError(SettingsEdit edit)
    {
        if (!string.IsNullOrWhiteSpace(edit.AlarmWebhookUrl) && !IsHttpUrl(edit.AlarmWebhookUrl))
        {
            return "异常呼叫地址不是合法的 http(s) 地址";
        }

        return null;
    }

    public static string? BusinessTimeZoneError(SettingsEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.BusinessTimeZoneId))
        {
            return null;
        }

        return DataTrace.Domain.Time.BusinessTimeZone.IsValidId(edit.BusinessTimeZoneId)
            ? null
            : $"无法识别业务时区「{edit.BusinessTimeZoneId.Trim()}」；请填写如 Asia/Shanghai 或留空继承旧安装环境";
    }

    public static string? RequiredError(SettingsEdit edit)
        => edit.ScanIntervalMs is null ? "扫描间隔不能为空"
            : edit.WriteRetryCount is null ? "写回重试次数不能为空"
            : edit.WriteRetryDelayMs is null ? "写回重试间隔不能为空"
            : edit.RetentionYears is null ? "保留年数不能为空"
            : edit.AuditRetentionYears is null ? "审计保留年数不能为空"
            : edit.MesTimeoutSeconds is null ? "MES 超时不能为空"
            : edit.MesAcceptedTimeoutMinutes is null ? "MES 已受理超时不能为空"
            : edit.ShiftStartHour is null ? "班次起点不能为空"
            : edit.ShiftLengthHours is null ? "班次时长不能为空"
            : null;

    public static SystemSettings Apply(SystemSettings latest, SettingsEdit edit, SettingsEdit loaded)
    {
        var target = latest.Clone();
        if (edit.ScanIntervalMs != loaded.ScanIntervalMs)
        {
            target.ScanIntervalMs = edit.ScanIntervalMs!.Value;
        }

        if (edit.WriteRetryCount != loaded.WriteRetryCount)
        {
            target.WriteRetryCount = edit.WriteRetryCount!.Value;
        }

        if (edit.WriteRetryDelayMs != loaded.WriteRetryDelayMs)
        {
            target.WriteRetryDelayMs = edit.WriteRetryDelayMs!.Value;
        }

        if (edit.RetentionYears != loaded.RetentionYears)
        {
            target.RetentionYears = edit.RetentionYears!.Value;
        }

        if (edit.AuditRetentionYears != loaded.AuditRetentionYears)
        {
            target.AuditRetentionYears = edit.AuditRetentionYears!.Value;
        }

        if (edit.MesTimeoutSeconds != loaded.MesTimeoutSeconds)
        {
            target.MesTimeoutSeconds = edit.MesTimeoutSeconds!.Value;
        }

        if (edit.MesAcceptedTimeoutMinutes != loaded.MesAcceptedTimeoutMinutes)
        {
            target.MesAcceptedTimeoutMinutes = edit.MesAcceptedTimeoutMinutes!.Value;
        }

        if (edit.ShiftStartHour != loaded.ShiftStartHour)
        {
            target.ShiftStartHour = edit.ShiftStartHour!.Value;
        }

        if (edit.ShiftLengthHours != loaded.ShiftLengthHours)
        {
            target.ShiftLengthHours = edit.ShiftLengthHours!.Value;
        }

        if (edit.CollectEnabled != loaded.CollectEnabled)
        {
            target.CollectEnabled = edit.CollectEnabled;
        }

        if (edit.MesEnabled != loaded.MesEnabled)
        {
            target.MesEnabled = edit.MesEnabled;
        }

        var endpoint = Normalize(edit.MesEndpoint);
        if (!string.Equals(endpoint, Normalize(loaded.MesEndpoint), StringComparison.Ordinal))
        {
            target.MesEndpoint = endpoint;
        }

        var alarmWebhook = Normalize(edit.AlarmWebhookUrl);
        if (!string.Equals(alarmWebhook, Normalize(loaded.AlarmWebhookUrl), StringComparison.Ordinal))
        {
            target.AlarmWebhookUrl = alarmWebhook;
        }

        var businessTimeZone = Normalize(edit.BusinessTimeZoneId);
        if (!string.Equals(businessTimeZone, Normalize(loaded.BusinessTimeZoneId), StringComparison.Ordinal))
        {
            target.BusinessTimeZoneId = businessTimeZone ?? "";
        }

        if (edit.MesReceiptMode != loaded.MesReceiptMode)
        {
            target.MesReceiptMode = edit.MesReceiptMode;
        }

        ApplyText(edit.MesSuccessField, loaded.MesSuccessField, v => target.MesSuccessField = v ?? "success");
        ApplyText(edit.MesBusinessCodeField, loaded.MesBusinessCodeField, v => target.MesBusinessCodeField = v ?? "code");
        ApplyText(edit.MesReceiptNoField, loaded.MesReceiptNoField, v => target.MesReceiptNoField = v ?? "receiptNo");
        ApplyText(edit.MesErrorMessageField, loaded.MesErrorMessageField, v => target.MesErrorMessageField = v ?? "message");
        ApplyText(edit.MesRetryableField, loaded.MesRetryableField, v => target.MesRetryableField = v ?? "retryable");
        ApplyText(edit.MesSuccessValues, loaded.MesSuccessValues, v => target.MesSuccessValues = v ?? "true,0,OK,SUCCESS");
        ApplyText(edit.MesAcceptedValues, loaded.MesAcceptedValues, v => target.MesAcceptedValues = v ?? "202,ACCEPTED,PENDING,PROCESSING");
        var queryEndpoint = Normalize(edit.MesQueryEndpoint);
        if (!string.Equals(queryEndpoint, Normalize(loaded.MesQueryEndpoint), StringComparison.Ordinal))
        {
            target.MesQueryEndpoint = queryEndpoint;
        }

        return target;
    }

    public static string? MesQueryEndpointError(SettingsEdit edit)
    {
        if (!string.IsNullOrWhiteSpace(edit.MesQueryEndpoint) && !IsHttpUrl(edit.MesQueryEndpoint))
        {
            return "MES 回查地址不是合法的 http(s) 地址";
        }

        return null;
    }

    public static string? MesReceiptMappingError(SettingsEdit edit)
    {
        if (edit.MesAcceptedTimeoutMinutes is { } minutes)
        {
            var timeoutError = SettingsLimits.MesAcceptedTimeoutError(minutes);
            if (timeoutError is not null)
            {
                return timeoutError;
            }
        }

        return MesQueryEndpointError(edit);
    }

    private static void ApplyText(string? editValue, string? loadedValue, Action<string?> setter)
    {
        var normalized = Normalize(editValue);
        if (!string.Equals(normalized, Normalize(loadedValue), StringComparison.Ordinal))
        {
            setter(normalized);
        }
    }

    public static string Summarize(SystemSettings settings)
        => $"scan={settings.ScanIntervalMs}ms; retry={settings.WriteRetryCount}×{settings.WriteRetryDelayMs}ms; retentionYears={settings.RetentionYears}; " +
           $"auditRetentionYears={settings.AuditRetentionYears}; collect={settings.CollectEnabled}; mes={settings.MesEnabled}; " +
           $"mesTimeout={settings.MesTimeoutSeconds}s; mesReceiptMode={settings.MesReceiptMode}; " +
           $"mesAcceptedTimeout={settings.MesAcceptedTimeoutMinutes}m; shift={settings.ShiftStartHour:00}:00×{settings.ShiftLengthHours}h; " +
           $"timeZone={settings.BusinessTimeZoneId}; " +
           $"endpoint={settings.MesEndpoint}; alarmWebhook={settings.AlarmWebhookUrl}";

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsHttpUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
