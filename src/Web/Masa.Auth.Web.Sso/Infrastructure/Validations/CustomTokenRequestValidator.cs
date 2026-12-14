// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using MasaGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Infrastructure.Validations;

public class CustomTokenRequestValidator : ICustomTokenRequestValidator
{
    // 旧版 grant_type=impersonation（已过时，但 Program.cs 仍在注册它的验证器）。
    // 常量带 [Obsolete]，在这里集中抑制一次警告，下面的单活判定用这个名字。
#pragma warning disable CS0618
    const string LegacyImpersonationGrantType = MasaGrantType.IMPERSONATION;
#pragma warning restore CS0618

    readonly PersistedGrantDbContext _persistedGrantDbContext;
    readonly ILogger<CustomTokenRequestValidator> _logger;
    readonly IKickWatermarkReader _revocations;

    public CustomTokenRequestValidator(PersistedGrantDbContext persistedGrantDbContext, ILogger<CustomTokenRequestValidator> logger, IKickWatermarkReader revocations)
    {
        _persistedGrantDbContext = persistedGrantDbContext;
        _logger = logger;
        _revocations = revocations;
    }

    public async Task ValidateAsync(CustomTokenRequestValidationContext context)
    {
        var request = context.Result.ValidatedRequest;
        request.Client.AlwaysSendClientClaims = true;
        context.Result.CustomResponse ??= new Dictionary<string, object>();
        context.Result.CustomResponse["api_version"] = "v1.0";

        if (request.GrantType is "authorization_code" or "refresh_token")
        {
            var sid = request.RefreshToken?.SessionId ?? request.AuthorizationCode?.SessionId ?? request.SessionId;
            var subject = request.RefreshToken?.Subject ?? request.AuthorizationCode?.Subject ?? request.Subject;
            if (subject != null && await _revocations.IsRevokedAsync(subject, sid, request.Client.ClientId))
            {
                context.Result.IsError = true;
                context.Result.Error = "invalid_grant";
                return;
            }
        }

        if (request.GrantType == OidcConstants.GrantTypes.RefreshToken)
        {
            // IS4 does not populate the request sid on refresh. Carry the sid of the original login (browser session
            // or App session) into the renewed tokens even when UpdateAccessTokenClaimsOnRefresh is set, so session-level
            // kicks (sid watermark) still match them. auth_time is unchanged by a refresh, which is what the sub-level
            // watermark compares against.
            if (string.IsNullOrEmpty(request.SessionId) && !string.IsNullOrEmpty(request.RefreshToken?.SessionId))
                request.SessionId = request.RefreshToken.SessionId;

            await PruneConsumedRefreshTokensAsync(request);
        }
        else if (string.IsNullOrEmpty(request.SessionId) && request.ValidatedResources?.Resources?.OfflineAccess == true
                 // 不参与单活的授权类型：浏览器 code / device 流（有 sid，属于 Web 渠道），以及两种管理员模拟——
                 // 模拟签发的 subject 是被模拟者，但这不是被模拟者自己的登录，不能顶掉对方真实的 App 会话
                 // （旧版 impersonation 与 RFC 8693 token-exchange 同理，漏掉任何一个，模拟就会把对方踢下线）
                 && request.GrantType is not ("authorization_code" or "urn:ietf:params:oauth:grant-type:device_code"
                     or MasaGrantType.TOKEN_EXCHANGE or LegacyImpersonationGrantType)
                 && request.Subject?.FindFirst(JwtClaimTypes.Subject) != null)
        {
            // Single-active: this login replaces the previous login of the same user on the same client.
            request.SessionId = OnlineUserConsts.AppSessionPrefix + Guid.NewGuid().ToString("N");
            await RevokeStaleAppSessionsAsync(request);
        }
    }

    async Task RevokeStaleAppSessionsAsync(ValidatedTokenRequest request)
    {
        var subjectId = request.Subject?.FindFirst(JwtClaimTypes.Subject)?.Value;
        var clientId = request.Client.ClientId;
        if (string.IsNullOrEmpty(subjectId) || string.IsNullOrEmpty(clientId)) return;

        try
        {
            // IS4 issues the new refresh_token row after this validator, so the previous login's
            // whole chain (live + consumed rows) can be removed without touching the current one.
            var revoked = await RefreshTokenGrantFilters.StaleAppSessions(_persistedGrantDbContext.PersistedGrants,
                subjectId, clientId).ExecuteDeleteAsync();
            if (revoked > 0)
            {
                _logger.LogInformation(
                    "Single-active App session policy: revoked {Count} stale refresh_token grant(s) of subject {SubjectId} on client {ClientId}",
                    revoked, subjectId, clientId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Single-active App session policy: failed to revoke stale refresh_token grants of subject {SubjectId} on client {ClientId}",
                subjectId, clientId);
        }
    }

    async Task PruneConsumedRefreshTokensAsync(ValidatedTokenRequest request)
    {
        var token = request.RefreshToken;
        if (token == null || request.Client.RefreshTokenUsage != TokenUsage.OneTimeOnly
            || string.IsNullOrEmpty(token.SubjectId) || string.IsNullOrEmpty(token.ClientId)) return;

        try
        {
            // The current row is still live here; only older consumed rows of this login can match.
            await RefreshTokenGrantFilters.ConsumedInChain(_persistedGrantDbContext.PersistedGrants,
                token.SubjectId, token.ClientId, token.SessionId).ExecuteDeleteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prune consumed refresh_token rows of subject {SubjectId} on client {ClientId}",
                token.SubjectId, token.ClientId);
        }
    }
}
