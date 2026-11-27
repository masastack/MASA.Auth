using IdentityServer4.ResponseHandling;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

public sealed class ClientSessionInteraction(Microsoft.AspNetCore.Authentication.ISystemClock clock,
    ILogger<AuthorizeInteractionResponseGenerator> logger, IConsentService consent, IProfileService profile,
    IKickWatermarkReader revocations) : AuthorizeInteractionResponseGenerator(clock, logger, consent, profile)
{
    protected override async Task<InteractionResponse> ProcessLoginAsync(ValidatedAuthorizeRequest request)
    {
        var result = await base.ProcessLoginAsync(request);
        if (!result.IsLogin && !result.IsError && !result.IsRedirect && request.Subject?.FindFirst("sub")?.Value is string sub
            && !string.IsNullOrEmpty(request.SessionId) && await revocations.IsClientRevokedAsync(sub, request.SessionId, request.Client.ClientId))
        {
            // The base ProcessInteractionAsync converts IsLogin + prompt=none into login_required.
            // Interactive sign-in creates a fresh cookie sid; the old tuple stays revoked.
            return new InteractionResponse { IsLogin = true };
        }
        return result;
    }
}
