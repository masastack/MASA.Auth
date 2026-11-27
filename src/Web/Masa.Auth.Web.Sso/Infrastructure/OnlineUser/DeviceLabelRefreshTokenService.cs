using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

public sealed class DeviceLabelRefreshTokenService(IRefreshTokenStore store, IProfileService profiles,
    Microsoft.AspNetCore.Authentication.ISystemClock clock, ILogger<DefaultRefreshTokenService> logger,
    IHttpContextAccessor http) : DefaultRefreshTokenService(store, profiles, clock, logger)
{
    public override Task<string> CreateRefreshTokenAsync(ClaimsPrincipal subject, Token accessToken, IdentityServer4.Models.Client client)
    {
        // Initial token-only login. Rotation uses UpdateRefreshTokenAsync and preserves the description.
        if (OnlineUserConsts.IsAppSession(accessToken.Claims.FirstOrDefault(c => c.Type == "sid")?.Value))
            accessToken.Description = LoginDevice.Description(http.HttpContext?.Request.Headers.UserAgent.ToString());
        return base.CreateRefreshTokenAsync(subject, accessToken, client);
    }
}
