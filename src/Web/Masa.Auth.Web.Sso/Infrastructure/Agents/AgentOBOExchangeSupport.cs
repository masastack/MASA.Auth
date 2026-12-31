// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Text.Json;
using IdentityModel;
using IdentityServer4;
using IdentityServer4.Stores;
using IdentityServer4.Validation;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Masa.BuildingBlocks.StackSdks.Auth;

namespace Masa.Auth.Web.Sso.Infrastructure.Agents;

public sealed record OBOAuditInfo(string AgentCode, Guid AgentId, Guid UserId, string ResourceName, string ScopeSummary);

/// <summary>
/// Agent OBO 委派换票支持（RFC 8693 delegation，非管理员模拟）。
/// 由 TokenExchangeGrantValidator 在 subject_token_type == access_token 时分发调用；管理员模拟 user-id 分支完全不动。
/// 委派只收窄不放大：scope = 目标 resource ∩ Agent 角色已授权的权限 scope（目录 GrantedScopes） ∩ subject_token 原 scope；
/// 任意客户端签发的用户 token 均可作为 subject_token 来源。
/// 用户停用/删除/踢下线由踢人水位线覆盖：ValidateAccessTokenAsync 内已做基础检查（fail-open），这里再做一次 fail-closed 严格读取作为换票闸门；
/// 签发的 OBO 令牌保留 subject_token 的原 auth_time 与 sid，避免换票把被踢会话洗成新登录，并让单会话踢人水位线继续生效。
/// </summary>
public sealed class AgentOBOExchangeSupport
{
    readonly ITokenValidator _tokenValidator;
    readonly IKickWatermarkReader _kickWatermarks;
    readonly IAgentCatalogClient _agentCatalog;
    readonly IResourceStore _resourceStore;
    readonly ILogger<AgentOBOExchangeSupport> _logger;

    public AgentOBOExchangeSupport(
        ITokenValidator tokenValidator,
        IKickWatermarkReader kickWatermarks,
        IAgentCatalogClient agentCatalog,
        IResourceStore resourceStore,
        ILogger<AgentOBOExchangeSupport> logger)
    {
        _tokenValidator = tokenValidator;
        _kickWatermarks = kickWatermarks;
        _agentCatalog = agentCatalog;
        _resourceStore = resourceStore;
        _logger = logger;
    }

    public async Task<OBOAuditInfo?> ValidateAsync(ExtensionGrantValidationContext context)
    {
        var request = context.Request;
        var client = request.Client;

        if (!client.RequireClientSecret)
        {
            return Fail(context, TokenRequestErrors.InvalidClient, "Agent OBO requires a confidential client.");
        }
        if (ImpersonationPolicy.RequestsOfflineAccess(request.RequestedScopes, request.Raw["scope"]))
        {
            return Fail(context, TokenRequestErrors.InvalidScope, "offline_access is not allowed for Agent OBO delegation.");
        }

        request.AccessTokenLifetime = Math.Min(
            Math.Min(request.AccessTokenLifetime, client.AccessTokenLifetime),
            AgentAuthRedisKeys.MaxAgentAccessTokenLifetimeSeconds);

        if (!string.IsNullOrWhiteSpace(request.Raw[OidcConstants.TokenRequest.ActorToken]))
        {
            return Fail(context, TokenRequestErrors.InvalidRequest, "actor_token is not accepted in Agent OBO delegation; the authenticated client is the actor.");
        }

        var requestedTokenType = request.Raw[OidcConstants.TokenRequest.RequestedTokenType];
        if (!string.IsNullOrEmpty(requestedTokenType)
            && requestedTokenType != OidcConstants.TokenTypeIdentifiers.AccessToken)
        {
            return Fail(context, TokenRequestErrors.InvalidRequest, "Only access_token requested_token_type is supported.");
        }

        var resourceValues = request.Raw.GetValues("resource");
        if (resourceValues == null || resourceValues.Length != 1 || string.IsNullOrWhiteSpace(resourceValues[0]))
        {
            return Fail(context, TokenRequestErrors.InvalidRequest, "Exactly one resource parameter is required.", McpTokenConstants.InvalidTarget);
        }
        var resourceName = resourceValues[0];
        var targetApiResource = (await _resourceStore.GetAllResourcesAsync()).ApiResources.FirstOrDefault(r => r.Name == resourceName && r.Enabled);
        if (targetApiResource == null)
        {
            return Fail(context, TokenRequestErrors.InvalidRequest, "Unknown or disabled target resource.", McpTokenConstants.InvalidTarget);
        }

        var subjectToken = request.Raw[OidcConstants.TokenRequest.SubjectToken];
        if (string.IsNullOrWhiteSpace(subjectToken))
            return Fail(context, TokenRequestErrors.InvalidGrant, "subject_token is required.");

        var validation = await _tokenValidator.ValidateAccessTokenAsync(subjectToken, null);
        if (validation.IsError || validation.Claims == null)
            return Fail(context, TokenRequestErrors.InvalidGrant, "Invalid subject_token.");

        var subText = validation.Claims.FirstOrDefault(c => c.Type == JwtClaimTypes.Subject)?.Value;
        if (!Guid.TryParse(subText, out var userId))
            return Fail(context, TokenRequestErrors.InvalidGrant, "subject_token subject is not a user id.");

        if (validation.Claims.Any(c => c.Type == JwtClaimTypes.Actor) || validation.Claims.Any(c => c.Type == McpTokenConstants.AgentIdClaim))
            return Fail(context, TokenRequestErrors.InvalidGrant, "Nested delegation or agent-token subject is not allowed.");

        var deniedMethods = ImpersonationPolicy.FindDeniedAuthenticationMethods(
            validation.Claims.Where(c => c.Type == JwtClaimTypes.AuthenticationMethod).Select(c => c.Value),
            TokenExchangeGrantValidator.DeniedActorAuthenticationMethods);
        if (deniedMethods.Count > 0)
            return Fail(context, TokenRequestErrors.InvalidGrant, "Subject token authentication method is not allowed for delegation.");

        // 水位线时间比较依赖 auth_time：缺失时令牌侧规则会按未踢放行，不能拿来做换票依据
        if (!long.TryParse(validation.Claims.FirstOrDefault(c => c.Type == "auth_time")?.Value, out var authTimeSeconds))
            return Fail(context, TokenRequestErrors.InvalidGrant, "Subject token is missing auth_time.");

        var sid = validation.Claims.FirstOrDefault(c => c.Type == JwtClaimTypes.SessionId)?.Value;
        try
        {
            var subject = new ClaimsPrincipal(new ClaimsIdentity(validation.Claims, "subject_token"));
            var subjectClientId = validation.Claims.FirstOrDefault(c => c.Type == JwtClaimTypes.ClientId)?.Value;
            if (await _kickWatermarks.IsRevokedAsync(subject, sid, subjectClientId))
                return Fail(context, TokenRequestErrors.InvalidGrant, "Subject user has been revoked or disabled.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OBO subject watermark read failed for user {UserId}; failing closed", userId);
            return Fail(context, TokenRequestErrors.InvalidGrant, "Subject user status check failed (watermark unavailable).");
        }

        AgentCatalogEntry? agent;
        try
        {
            agent = await _agentCatalog.ResolveAsync(client.ClientId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent catalog lookup failed for client {ClientId} during OBO; failing closed", client.ClientId);
            return Fail(context, TokenRequestErrors.InvalidGrant, "Agent info lookup failed (fail-closed).");
        }

        if (agent is not { AgentEnabled: true })
            return Fail(context, TokenRequestErrors.UnauthorizedClient, "Client is not bound to an enabled Agent.");

        // scope 严格取交集：目标 resource ∩ Agent 角色已授权 scope（Redis 目录实时 GrantedScopes）∩ subject_token 自身 scope；
        // 请求省略 scope 时不放大。不按 Client.AllowedScopes 限制（Client.AllowedScopes 仅作准入已由 AgentMcpClientStore 放开），权限边界由此交集决定。
        var grantedScopes = agent.GrantedScopes.ToHashSet(StringComparer.Ordinal);
        var subjectScopes = validation.Claims
            .Where(c => c.Type == "scope")
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.Ordinal);
        var intersectedScopes = request.ValidatedResources.Resources.ApiScopes
            .Select(s => s.Name)
            .Where(s => grantedScopes.Contains(s) && subjectScopes.Contains(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (!McpResourceValidator.NarrowToResourceAndScopes(
                request.ValidatedResources, targetApiResource, intersectedScopes, keepIdentityResources: false, keepOfflineAccess: false))
        {
            return Fail(context, TokenRequestErrors.InvalidScope, "Delegated scopes intersection with subject_token scopes is empty.");
        }

        var agentId = agent.AgentId;
        var actJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["sub"] = agentId.ToString() });
        var claims = new List<Claim>
        {
            new(JwtClaimTypes.Actor, actJson, IdentityServerConstants.ClaimValueTypes.Json),
            new(McpTokenConstants.AgentIdClaim, agentId.ToString()),
            new(McpTokenConstants.PrincipalTypeClaim, "user_delegated")
        };

        // auth_time 用用户原登录时刻（非换票时刻），sid 透传给 IS4 写入令牌：被踢会话换票后仍受原水位线约束
        request.SessionId = sid;
        context.Result = new GrantValidationResult(
            userId.ToString(),
            "agent_obo",
            DateTimeOffset.FromUnixTimeSeconds(authTimeSeconds).UtcDateTime,
            claims);
        context.Result.CustomResponse ??= new Dictionary<string, object>();
        context.Result.CustomResponse[OidcConstants.TokenResponse.IssuedTokenType] = OidcConstants.TokenTypeIdentifiers.AccessToken;

        var scopeSummary = string.Join(" ", request.ValidatedResources.ParsedScopes.Select(p => p.RawValue).Take(20));
        return new OBOAuditInfo(agent.AgentCode, agentId, userId, resourceName, scopeSummary);
    }

    static OBOAuditInfo? Fail(ExtensionGrantValidationContext context, TokenRequestErrors tokenError, string description, string? customErrorCode = null)
    {
        context.Result = new GrantValidationResult
        {
            IsError = true,
            Error = customErrorCode ?? ConvertError(tokenError),
            ErrorDescription = description,
            CustomResponse = new Dictionary<string, object>()
        };
        return null;
    }

    static string ConvertError(TokenRequestErrors error)
    {
        return error switch
        {
            TokenRequestErrors.InvalidClient => "invalid_client",
            TokenRequestErrors.InvalidRequest => "invalid_request",
            TokenRequestErrors.UnauthorizedClient => "unauthorized_client",
            TokenRequestErrors.UnsupportedGrantType => "unsupported_grant_type",
            TokenRequestErrors.InvalidScope => "invalid_scope",
            _ => "invalid_grant"
        };
    }
}
