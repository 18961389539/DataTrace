using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Identity;

/// <summary>Rechecks a Blazor circuit against current Identity records before each sensitive write.</summary>
public sealed class ConfigurationAuthorizer : IConfigurationAuthorizer
{
    private readonly AuthenticationStateProvider? _authenticationStateProvider;
    private readonly IdentitySessionValidator _validator;
    private readonly ILogger<ConfigurationAuthorizer> _logger;

    public ConfigurationAuthorizer(
        IServiceScopeFactory scopeFactory,
        IOptions<IdentityOptions> identityOptions,
        ILogger<ConfigurationAuthorizer> logger,
        AuthenticationStateProvider? authenticationStateProvider = null)
    {
        _authenticationStateProvider = authenticationStateProvider;
        _validator = new IdentitySessionValidator(scopeFactory, identityOptions);
        _logger = logger;
    }

    public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default)
        => AuthorizeRoleAsync(actor, [Domain.Constants.AppRoles.Administrator, Domain.Constants.AppRoles.Engineer], cancellationToken);

    public async Task AuthorizeRoleAsync(
        string actor,
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_authenticationStateProvider is null)
        {
            Reject(actor, "当前运行环境未提供认证会话，已拒绝敏感操作");
        }

        var principal = (await _authenticationStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        await ValidatePrincipalAsync(principal, actor, allowedRoles, cancellationToken).ConfigureAwait(false);
    }

    public async Task AuthorizeCurrentRoleAsync(
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default)
    {
        if (_authenticationStateProvider is null)
        {
            Reject("", "当前运行环境未提供认证会话，已拒绝敏感操作");
        }

        var principal = (await _authenticationStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        var actor = principal.Identity?.Name ?? "";
        await ValidatePrincipalAsync(principal, actor, allowedRoles, cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidatePrincipalAsync(
        ClaimsPrincipal principal,
        string actor,
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            Reject(actor, "当前会话已失效，请重新登录后再操作");
        }

        var name = principal.Identity.Name;
        if (!string.IsNullOrWhiteSpace(actor)
            && !string.Equals(name, actor, StringComparison.OrdinalIgnoreCase))
        {
            Reject(actor, "当前会话身份与操作人不一致，已拒绝操作");
        }

        var result = await _validator.ValidateAsync(principal, allowedRoles, cancellationToken).ConfigureAwait(false);
        if (!result.IsValid)
        {
            Reject(string.IsNullOrWhiteSpace(actor) ? name ?? "" : actor,
                result.FailureReason ?? "当前账号已无执行该操作的权限，操作已拒绝");
        }
    }

    [DoesNotReturn]
    private void Reject(string actor, string reason)
    {
        _logger.LogWarning("Sensitive action denied for {Actor}: {Reason}", actor, reason);
        throw new ConfigurationAuthorizationException(reason);
    }
}
