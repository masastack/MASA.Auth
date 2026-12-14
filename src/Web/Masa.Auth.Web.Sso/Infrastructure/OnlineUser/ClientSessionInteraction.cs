using IdentityServer4.ResponseHandling;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

public sealed class ClientSessionInteraction(Microsoft.AspNetCore.Authentication.ISystemClock clock,
    ILogger<AuthorizeInteractionResponseGenerator> logger, IConsentService consent, IProfileService profile,
    IKickWatermarkReader revocations) : AuthorizeInteractionResponseGenerator(clock, logger, consent, profile)
{
    protected override async Task<InteractionResponse> ProcessLoginAsync(ValidatedAuthorizeRequest request)
    {
        var result = await base.ProcessLoginAsync(request);
        if (result.IsLogin || result.IsError || result.IsRedirect || request.Subject?.FindFirst("sub")?.Value is not string sub
            || string.IsNullOrEmpty(request.SessionId))
        {
            return result;
        }

        bool revoked;
        try
        {
            revoked = await revocations.IsClientRevokedAsync(sub, request.SessionId, request.Client.ClientId);
        }
        catch (Exception ex)
        {
            // 水位线读失败（Redis 异常 / 超时）时 fail-open：按未撤销处理，不把授权流程打成 500；
            // 被踢客户端的 refresh 行已被删除、令牌侧检查仍在，兜底不依赖这一次读取
            logger.LogWarning(ex,
                "Failed to read the client revocation marker for subject {SubjectId} (client {ClientId}); treating the session as active",
                sub, request.Client.ClientId);
            return result;
        }

        if (!revoked)
        {
            return result;
        }

        // The base ProcessInteractionAsync converts IsLogin + prompt=none into login_required.
        // Interactive sign-in creates a fresh cookie sid; the old tuple stays revoked.
        return new InteractionResponse { IsLogin = true };
    }
}
