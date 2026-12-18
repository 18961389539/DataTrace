using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Identity;

/// <summary>服务端二次验证：必须重新输入当前管理员密码，校验通过才放行并写入审计。</summary>
public sealed class StepUpVerifier(IServiceScopeFactory scopeFactory, ILogger<StepUpVerifier> logger) : IStepUpVerifier
{
    public async Task<StepUpResult> VerifyAsync(
        string actor,
        string password,
        StepUpOperation operation,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        actor = (actor ?? "").Trim();
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrEmpty(password))
        {
            return StepUpResult.Fail("请输入当前账号密码完成二次验证");
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(actor).ConfigureAwait(false);
        string? failure = null;
        if (user is null)
        {
            failure = "当前账号不可用，无法完成二次验证";
        }
        else if (user.IsDisabled)
        {
            failure = "账号已禁用，无法完成二次验证";
        }
        else if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            failure = "账号当前处于锁定状态，无法完成二次验证";
        }
        else if (!await users.CheckPasswordAsync(user, password).ConfigureAwait(false))
        {
            failure = "当前密码不正确，二次验证未通过";
        }

        await TryAuditAsync(
            scope.ServiceProvider,
            actor,
            operation,
            failure is null,
            failure ?? detail,
            cancellationToken).ConfigureAwait(false);

        return failure is null ? StepUpResult.Ok() : StepUpResult.Fail(failure);
    }

    private async Task TryAuditAsync(
        IServiceProvider services,
        string actor,
        StepUpOperation operation,
        bool succeeded,
        string? detail,
        CancellationToken cancellationToken)
    {
        try
        {
            var audit = services.GetService<IAuditLogger>();
            if (audit is null)
            {
                return;
            }

            await audit.WriteAsync(
                actor,
                "stepup.verify",
                "StepUp",
                operation.ToString(),
                null,
                JsonSerializer.Serialize(new
                {
                    operation = StepUpOperationText.Describe(operation),
                    succeeded,
                    detail
                }),
                cancellationToken,
                outcome: succeeded ? "Success" : "Denied",
                source: "StepUp 二次验证").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "写入二次验证审计失败：{Operation} {Actor}", operation, actor);
        }
    }
}
