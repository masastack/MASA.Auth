// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Stores;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using MasaGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Infrastructure.Validations;

public class CustomTokenRequestValidator : ICustomTokenRequestValidator
{
#pragma warning disable CS0618
    const string LegacyImpersonationGrantType = MasaGrantType.IMPERSONATION;
#pragma warning restore CS0618

    readonly PersistedGrantDbContext _persistedGrantDbContext;
    readonly ILogger<CustomTokenRequestValidator> _logger;
    readonly IKickWatermarkReader _revocations;
    readonly IAgentCatalogClient _agentCatalog;
    readonly IResourceStore _resourceStore;
    readonly IHttpContextAccessor _httpContextAccessor;
    readonly IMcpResourceCatalog _mcpCatalog;

    public CustomTokenRequestValidator(
        PersistedGrantDbContext persistedGrantDbContext,
        ILogger<CustomTokenRequestValidator> logger,
        IKickWatermarkReader revocations,
        IAgentCatalogClient agentCatalog,
        IResourceStore resourceStore,
        IHttpContextAccessor httpContextAccessor,
        IMcpResourceCatalog mcpCatalog)
    {
        _persistedGrantDbContext = persistedGrantDbContext;
        _logger = logger;
        _revocations = revocations;
        _agentCatalog = agentCatalog;
        _resourceStore = resourceStore;
        _httpContextAccessor = httpContextAccessor;
        _mcpCatalog = mcpCatalog ?? throw new ArgumentNullException(nameof(mcpCatalog));
    }

    public async Task ValidateAsync(CustomTokenRequestValidationContext context)
    {
        var request = context.Result.ValidatedRequest;
        if (!CimDClientMarker.IsDynamicCimd(request.Client))
        {
            request.Client.AlwaysSendClientClaims = true;
        }
        context.Result.CustomResponse ??= new Dictionary<string, object>();
        context.Result.CustomResponse["api_version"] = "v1.0";

        await ValidateMcpAsync(context);
        if (context.Result.IsError) return;
        request = context.Result.ValidatedRequest;

        if (request.GrantType is "authorization_code" or "refresh_token")
        {
            var sid = request.RefreshToken?.SessionId ?? request.AuthorizationCode?.SessionId ?? request.SessionId;
            var subject = request.RefreshToken?.Subject ?? request.AuthorizationCode?.Subject ?? request.Subject;
            try
            {
                if (subject != null && await _revocations.IsRevokedAsync(subject, sid, request.Client.ClientId))
                {
                    context.Result.IsError = true;
                    context.Result.Error = "invalid_grant";
                    return;
                }
            }
            catch (Exception ex)
            {
                // 与 UserProfileService.IsActiveAsync 一致：踢人水位线存储故障按未撤销放行（fail-open），不阻断全体登录/续期
                _logger.LogWarning(ex, "Failed to read kick watermark on token request for client {ClientId}; treating as not revoked", request.Client.ClientId);
            }
        }

        if (request.GrantType == OidcConstants.GrantTypes.RefreshToken)
        {
            if (string.IsNullOrEmpty(request.SessionId) && !string.IsNullOrEmpty(request.RefreshToken?.SessionId))
                request.SessionId = request.RefreshToken.SessionId;

            await PruneConsumedRefreshTokensAsync(request);
        }
        else if (string.IsNullOrEmpty(request.SessionId) && request.ValidatedResources?.Resources?.OfflineAccess == true
                 && request.GrantType is not ("authorization_code" or "urn:ietf:params:oauth:grant-type:device_code"
                     or MasaGrantType.TOKEN_EXCHANGE or LegacyImpersonationGrantType)
                 && request.Subject?.FindFirst(JwtClaimTypes.Subject) != null)
        {
            request.SessionId = OnlineUserConsts.AppSessionPrefix + Guid.NewGuid().ToString("N");
            await RevokeStaleAppSessionsAsync(request);
        }
    }

    /// <summary>
    /// token 端 MCP / Agent 收口（scope 收窄统一由上游 McpResourceValidator 与 OBO 完成，这里只做参数准入与 Agent 状态复核）：
    /// - 普通人类登录、普通无 resource client_credentials 与管理员模拟（user-id token-exchange）完全不受影响。
    /// - 动态 CIMD 强制 authorization_code + 单个有效 resource；Agent 客户端强制单个有效 resource 且启用状态正常。
    /// </summary>
    async Task ValidateMcpAsync(CustomTokenRequestValidationContext context)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext == null) return;

        var request = context.Result.ValidatedRequest;
        var client = request.Client;
        var isDynamicCimd = CimDClientMarker.IsDynamicCimd(client);
        var isClientCredentials = request.GrantType == OidcConstants.GrantTypes.ClientCredentials;
        var isTokenExchange = request.GrantType == McpTokenConstants.TokenExchangeGrantType;
        var isAuthorizationCode = request.GrantType == OidcConstants.GrantTypes.AuthorizationCode;

        var rawResources = request.Raw?.GetValues("resource");
        var hasResource = rawResources is { Length: > 0 };
        var validSingleResource = hasResource && rawResources!.Length == 1 && !string.IsNullOrWhiteSpace(rawResources[0]);

        // 请求/已授权 scope 属于 MCP 资源目录也按 MCP 请求处理：必须带单个有效 resource（防省略 resource 绕过 OAuth 2.1 收紧与 audience 收窄）
        var mcpScopes = await _mcpCatalog.GetScopeNamesAsync();
        var rawScope = request.Raw?["scope"] ?? string.Empty;
        var isMcpScopeRequest = mcpScopes.Count > 0
            && (rawScope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(mcpScopes.Contains)
                || request.ValidatedResources?.ParsedScopes?.Any(p => mcpScopes.Contains(p.ParsedName)) == true);

        // 查一次 Agent 目录（Redis Hash）：token-exchange 的 OBO 已在 AgentOBOExchangeSupport 查过，不重复查。
        AgentCatalogEntry? agent = null;
        if (!isDynamicCimd && !isTokenExchange && (hasResource || isClientCredentials))
        {
            try
            {
                agent = await _agentCatalog.ResolveAsync(client.ClientId, httpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Agent catalog lookup failed for client {ClientId}", client.ClientId);
                if (hasResource)
                {
                    SetError(context, OidcConstants.TokenErrors.InvalidGrant, "Failed to verify agent status.");
                    return;
                }
                agent = null; // 普通无 resource 机器请求：目录不可用不阻断原有签发
            }
        }
        var isAgentClient = agent != null;

        // resource 目标（启用 ApiResource）解析
        ApiResource? targetResource = null;
        if (isDynamicCimd || isAgentClient || isMcpScopeRequest)
        {
            if (!validSingleResource)
            {
                SetError(context, McpTokenConstants.InvalidTarget, "A single valid resource parameter is required.");
                return;
            }
        }
        if (validSingleResource)
        {
            targetResource = (await _resourceStore.GetAllResourcesAsync()).ApiResources
                .FirstOrDefault(r => r.Name == rawResources![0] && r.Enabled);
            if (targetResource == null)
            {
                SetError(context, McpTokenConstants.InvalidTarget, "Unknown or disabled target resource.");
                return;
            }
        }

        // 动态 CIMD 协议准入：只允许授权码，公共 CIMD 禁止携带客户端凭据
        if (isDynamicCimd)
        {
            if (!isAuthorizationCode)
            {
                SetError(context, OidcConstants.TokenErrors.UnsupportedGrantType, "CIMD clients only support authorization_code.");
                return;
            }
            if (!client.RequireClientSecret)
            {
                var authHeader = httpContext.Request.Headers.Authorization.ToString();
                if (!string.IsNullOrWhiteSpace(request.Raw?["client_secret"]) || !string.IsNullOrWhiteSpace(request.Raw?["client_assertion"])
                    || authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
                {
                    SetError(context, OidcConstants.TokenErrors.InvalidClient, "Public CIMD clients must not send client authentication credentials.");
                    return;
                }
            }
        }

        // client_credentials：普通无 resource 客户端完全不动；请求 MCP resource 则必须是启用的绑定 Agent
        if (isClientCredentials)
        {
            if (targetResource == null && !isAgentClient) return;
            if (!isAgentClient || !agent!.AgentEnabled)
            {
                SetError(context, OidcConstants.TokenErrors.InvalidClient, "Only an enabled bound Agent can use client_credentials for MCP resources.");
                return;
            }
            request.AccessTokenLifetime = Math.Min(request.AccessTokenLifetime, AgentAuthRedisKeys.MaxAgentAccessTokenLifetimeSeconds);
            if (request.ValidatedResources is null || request.ValidatedResources.Resources.ApiScopes.Count == 0)
            {
                SetError(context, OidcConstants.TokenErrors.InvalidScope, "No allowed scopes on the target resource.");
            }
            return;
        }

        // token-exchange（OBO 或管理员模拟）的 grant 逻辑已在 ExtensionGrantValidator 阶段完成，这里不再重复复核
        if (isTokenExchange) return;

        if (isAuthorizationCode && targetResource != null)
        {
            var codeScopes = request.AuthorizationCode?.RequestedScopes?.ToList() ?? new List<string>();
            var resourceScopeNames = targetResource.Scopes?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
            var identityScopeNames = (await _resourceStore.GetAllResourcesAsync()).IdentityResources
                .Select(ir => ir.Name).ToHashSet(StringComparer.Ordinal);
            var foreign = codeScopes.Where(s => !resourceScopeNames.Contains(s) && !identityScopeNames.Contains(s) && s != "offline_access").ToList();
            if (foreign.Count > 0)
            {
                SetError(context, McpTokenConstants.InvalidTarget, "Authorization code was issued for a different resource.");
                return;
            }
        }

        if ((isAuthorizationCode || request.GrantType == OidcConstants.GrantTypes.RefreshToken) && isAgentClient && !agent!.AgentEnabled)
        {
            SetError(context, OidcConstants.TokenErrors.InvalidGrant, "Agent is disabled.");
        }
    }

    static void SetError(CustomTokenRequestValidationContext context, string error, string description) =>
        context.Result = new TokenRequestValidationResult(context.Result.ValidatedRequest, error, description, context.Result.CustomResponse);

    async Task RevokeStaleAppSessionsAsync(ValidatedTokenRequest request)
    {
        var subjectId = request.Subject?.FindFirst(JwtClaimTypes.Subject)?.Value;
        var clientId = request.Client.ClientId;
        if (string.IsNullOrEmpty(subjectId) || string.IsNullOrEmpty(clientId)) return;

        try
        {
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
