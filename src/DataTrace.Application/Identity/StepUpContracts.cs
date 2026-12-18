namespace DataTrace.Application.Identity;

/// <summary>需要管理员重新输入当前密码二次验证的敏感操作。</summary>
public enum StepUpOperation
{
    ModifyAdministrator,
    CloseImportantAlarm,
    RollbackConfiguration,
    RestoreBackup,
    EnableMcpWrite,
    ModifyPlcAddress
}

public static class StepUpOperationText
{
    public static string Describe(StepUpOperation operation) => operation switch
    {
        StepUpOperation.ModifyAdministrator => "修改管理员",
        StepUpOperation.CloseImportantAlarm => "关闭重要报警",
        StepUpOperation.RollbackConfiguration => "回滚配置",
        StepUpOperation.RestoreBackup => "恢复备份",
        StepUpOperation.EnableMcpWrite => "开启 MCP 写入",
        StepUpOperation.ModifyPlcAddress => "修改 PLC 地址",
        _ => operation.ToString()
    };

    public static bool RequiresStepUp(StepUpOperation operation) => operation is not 0 || Enum.IsDefined(operation);
}

public sealed record StepUpResult(bool Succeeded, string? Error = null)
{
    public static StepUpResult Ok() => new(true);
    public static StepUpResult Fail(string error) => new(false, error);
}

/// <summary>执行敏感操作前重新校验当前管理员密码；服务端独立验证并写审计，不信任页面上的确认状态。</summary>
public interface IStepUpVerifier
{
    Task<StepUpResult> VerifyAsync(
        string actor,
        string password,
        StepUpOperation operation,
        string? detail = null,
        CancellationToken cancellationToken = default);
}
