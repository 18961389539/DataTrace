using System.Security.Claims;
using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Identity;

/// <summary>Creates the application user's standard Identity principal.</summary>
public sealed class ApplicationUserClaimsPrincipalFactory
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>
{
    public ApplicationUserClaimsPrincipalFactory(
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager,
        IOptions<IdentityOptions> options)
        : base(userManager, roleManager, options)
    {
    }

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var identity = await base.GenerateClaimsAsync(user).ConfigureAwait(false);
        if (user.RequirePasswordChange)
        {
            identity.AddClaim(new Claim(IdentityClaimTypes.RequirePasswordChange, "true"));
        }

        identity.AddClaim(new Claim(
            IdentityClaimTypes.PermissionVersion,
            user.PermissionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        return identity;
    }
}
