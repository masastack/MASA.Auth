// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Stores;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// 自定义授权请求验证器（运行于 IS4 标准参数、redirect_uri、scope/resource 验证之后）。
/// 只对带 resource 的请求或动态 CIMD 客户端做：resource 单值/启用校验（精确报 invalid_target）与 OAuth 2.1 收紧（code + PKCE S256 + https）。
/// scope/aud 收窄统一由上游 McpResourceValidator 完成，本类不重复裁剪、不查 Agent 目录。
/// </summary>
public sealed class McpAuthorizeRequestValidator : ICustomAuthorizeRequestValidator
{
    readonly IResourceStore _resourceStore;
    readonly IMcpResourceCatalog _mcpCatalog;

    public McpAuthorizeRequestValidator(IResourceStore resourceStore, IMcpResourceCatalog mcpCatalog)
    {
        _resourceStore = resourceStore;
        _mcpCatalog = mcpCatalog ?? throw new ArgumentNullException(nameof(mcpCatalog));
    }

    public async Task ValidateAsync(CustomAuthorizeRequestValidationContext context)
    {
        var request = context.Result.ValidatedRequest;
        var raw = request.Raw;
        var isDynamicCimd = CimDClientMarker.IsDynamicCimd(request.Client);
        var rawResources = raw.GetValues("resource");
        var hasResource = rawResources is { Length: > 0 };
        // 请求了 MCP 资源目录中的 scope 也按 MCP 请求处理：防预注册客户端不带 resource 只带 MCP scope 绕过 OAuth 2.1 收紧
        var mcpScopes = await _mcpCatalog.GetScopeNamesAsync();
        var isMcpScopeRequest = mcpScopes.Count > 0
            && ((request.RequestedScopes?.Any(mcpScopes.Contains) ?? false)
                || (request.ValidatedResources?.ParsedScopes?.Any(p => mcpScopes.Contains(p.ParsedName)) ?? false));
        if (!hasResource && !isDynamicCimd && !isMcpScopeRequest) return;

        if (!hasResource || rawResources!.Length != 1 || string.IsNullOrWhiteSpace(rawResources[0]))
        {
            context.Result = new AuthorizeRequestValidationResult(request, McpTokenConstants.InvalidTarget, "Exactly one valid resource parameter is required.");
            return;
        }

        var targetApiResource = (await _resourceStore.GetAllResourcesAsync()).ApiResources
            .FirstOrDefault(r => r.Name == rawResources[0] && r.Enabled);
        if (targetApiResource == null)
        {
            context.Result = new AuthorizeRequestValidationResult(request, McpTokenConstants.InvalidTarget, "Unknown or disabled target resource.");
            return;
        }

        if (!string.Equals(request.ResponseType, "code", StringComparison.Ordinal))
        {
            context.Result = new AuthorizeRequestValidationResult(request, "unsupported_response_type", "MCP requests only support response_type=code.");
            return;
        }

        if (string.IsNullOrWhiteSpace(request.CodeChallenge) || !string.Equals(request.CodeChallengeMethod, "S256", StringComparison.Ordinal))
        {
            context.Result = new AuthorizeRequestValidationResult(request, "invalid_request", "PKCE with S256 code_challenge_method is required.");
            return;
        }

        if (request.RedirectUri != null && !McpRedirectUriValidator.IsLoopbackHttpUri(request.RedirectUri)
            && !request.RedirectUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            context.Result = new AuthorizeRequestValidationResult(request, "invalid_request", "Non-loopback redirect_uri must use https.");
            return;
        }

        // 确保 ValidatedResources 严格限定在目标 resource（上游 IResourceValidator 已收窄则幂等不变，未收窄则在此兜底），并同步 RequestedScopes
        var validatedResources = request.ValidatedResources;
        if (validatedResources is null)
        {
            context.Result = new AuthorizeRequestValidationResult(request, "invalid_request", "Requested resources are invalid.");
            return;
        }
        var resourceScopeSet = targetApiResource.Scopes?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var keepScopes = validatedResources.Resources.ApiScopes
            .Where(s => resourceScopeSet.Contains(s.Name)).Select(s => s.Name).ToList();
        if (!McpResourceValidator.NarrowToResourceAndScopes(
                validatedResources, targetApiResource, keepScopes, keepIdentityResources: true, keepOfflineAccess: validatedResources.Resources.OfflineAccess))
        {
            context.Result = new AuthorizeRequestValidationResult(request, "invalid_scope", "No scopes available on the target resource.");
            return;
        }

        request.RequestedScopes = validatedResources.ParsedScopes
            .Select(p => p.ParsedName).Distinct(StringComparer.Ordinal).ToList();
    }
}
