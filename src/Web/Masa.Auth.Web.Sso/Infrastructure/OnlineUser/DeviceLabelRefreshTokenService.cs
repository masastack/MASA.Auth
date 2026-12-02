using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

public sealed class DeviceLabelRefreshTokenService(IRefreshTokenStore store, IProfileService profiles,
    Microsoft.AspNetCore.Authentication.ISystemClock clock, ILogger<DefaultRefreshTokenService> logger,
    IHttpContextAccessor http) : DefaultRefreshTokenService(store, profiles, clock, logger)
{
    public override Task<string> CreateRefreshTokenAsync(ClaimsPrincipal subject, Token accessToken, IdentityServer4.Models.Client client)
    {
        // Initial token-only login. Rotation uses UpdateRefreshTokenAsync and preserves the description,
        // so the device label and the login IP both describe the login, not the latest renewal.
        if (OnlineUserConsts.IsAppSession(accessToken.Claims.FirstOrDefault(c => c.Type == "sid")?.Value))
        {
            var context = http.HttpContext;
            accessToken.Description = LoginDevice.Description(
                context?.Request.Headers.UserAgent.ToString(),
                context?.Connection.RemoteIpAddress);
        }
        return base.CreateRefreshTokenAsync(subject, accessToken, client);
    }
}
