using DataTrace.Application.Identity;
using DataTrace.Web.Components.Dialogs;
using MudBlazor;

namespace DataTrace.Web.Services;

/// <summary>二次验证的结果：取消时 Error 为空（不弹错误提示）；密码校验失败时带回服务端原因。</summary>
public sealed record StepUpPromptResult(bool Verified, string? Error)
{
    public static StepUpPromptResult Cancelled => new(false, null);
}

/// <summary>
/// 敏感操作的二次验证入口：先弹密码确认框，再把用户输入的当前密码交给服务端
/// <see cref="IStepUpVerifier"/> 核对（服务端从 Identity 重新读取账号状态与密码哈希并写审计）。
/// 页面只是触发入口，不自行判断密码是否正确。
/// </summary>
public static class StepUpExtensions
{
    public static async Task<StepUpPromptResult> RequireStepUpAsync(
        this IDialogService dialogs,
        IStepUpVerifier verifier,
        string actor,
        StepUpOperation operation,
        string detail,
        string? title = null,
        string? message = null,
        string? yesText = null,
        CancellationToken cancellationToken = default)
    {
        var operationText = StepUpOperationText.Describe(operation);
        var dialogTitle = string.IsNullOrWhiteSpace(title) ? $"二次验证 · {operationText}" : title;
        var parameters = new DialogParameters<StepUpDialog>
        {
            { x => x.Title, dialogTitle },
            {
                x => x.Message,
                string.IsNullOrWhiteSpace(message)
                    ? $"执行「{operationText}」前需要重新输入当前账号密码完成二次验证。{detail}"
                    : message
            },
            { x => x.YesText, string.IsNullOrWhiteSpace(yesText) ? "验证并继续" : yesText },
            { x => x.CancelText, "取消" }
        };
        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.ExtraSmall,
            CloseOnEscapeKey = true,
            FullWidth = true
        };

        var dialog = await dialogs.ShowAsync<StepUpDialog>(dialogTitle, parameters, options);
        var result = await dialog.Result;
        if (result is null || result.Canceled || result.Data is not string password)
        {
            return StepUpPromptResult.Cancelled;
        }

        if (string.IsNullOrEmpty(password))
        {
            return new StepUpPromptResult(false, "请输入当前账号密码完成二次验证");
        }

        var verified = await verifier.VerifyAsync(actor, password, operation, detail, cancellationToken);
        return new StepUpPromptResult(verified.Succeeded, verified.Error);
    }
}
