// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using MasaGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Infrastructure.Validations;

public class CustomTokenRequestValidator : ICustomTokenRequestValidator
{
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

        // Only a new authenticated user grant may bind the current generation. Never
        // promote a stored code, device code or refresh token to the latest generation.
        else if (request.GrantType != "urn:ietf:params:oauth:grant-type:device_code" && request.Subject != null)
            await _revocations.BindAsync(request.Subject);

        if (request.GrantType == OidcConstants.GrantTypes.RefreshToken)
        {
            // IS4 does not populate the request sid on refresh. Carry the same login id
            // into replacement tokens even when UpdateAccessTokenClaimsOnRefresh is set.
            if (string.IsNullOrEmpty(request.SessionId) && !string.IsNullOrEmpty(request.RefreshToken?.SessionId))
                request.SessionId = request.RefreshToken.SessionId;

            await PruneConsumedRefreshTokensAsync(request);
        }
        else if (string.IsNullOrEmpty(request.SessionId) && request.ValidatedResources?.Resources?.OfflineAccess == true
                 && request.GrantType is not ("authorization_code" or "urn:ietf:params:oauth:grant-type:device_code" or MasaGrantType.TOKEN_EXCHANGE)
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
