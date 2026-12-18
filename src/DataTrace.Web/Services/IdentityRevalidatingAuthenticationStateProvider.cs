using DataTrace.Application.Identity;
using DataTrace.Infrastructure.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DataTrace.Web.Services;

/// <summary>
/// Periodically revalidates an open Blazor circuit against the current Identity user, roles and permission version.
/// Covers user deletion, lockout, password change, role revocation and MCP token revocation (permission version bump).
/// </summary>
public sealed class IdentityRevalidatingAuthenticationStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private readonly IdentitySessionValidator _validator;

    public IdentityRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory,
        IOptions<IdentityOptions> identityOptions)
        : base(loggerFactory)
    {
        _validator = new IdentitySessionValidator(scopeFactory, identityOptions);
    }

    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(5);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _validator.ValidateAsync(authenticationState.User, null, cancellationToken)
            .ConfigureAwait(false);
        return result.IsValid;
    }
}
