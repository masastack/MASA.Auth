// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// IResourceValidator 装饰器：当请求带合法 RFC 8707 resource（启用中的 ApiResource.Name）时，把验证结果收窄到该单一资源及其 API scope。
/// 未知/多值/禁用 resource 不在此改写为失败（保留给入口校验器按 RFC 8707 精确返回 invalid_target）；交集无业务 scope 时判失败（invalid_scope）。
/// 同时承担唯一的 NarrowToResourceAndScopes 集合裁剪实现，供本类与 OBO 共用。
/// </summary>
public sealed class McpResourceValidator : IResourceValidator
{
    readonly DefaultResourceValidator _inner;
    readonly IHttpContextAccessor _httpContextAccessor;
    readonly IResourceStore _resourceStore;

    public McpResourceValidator(DefaultResourceValidator inner, IHttpContextAccessor httpContextAccessor, IResourceStore resourceStore)
    {
        _inner = inner;
        _httpContextAccessor = httpContextAccessor;
        _resourceStore = resourceStore;
    }

    public async Task<ResourceValidationResult> ValidateRequestedResourcesAsync(ResourceValidationRequest request)
    {
        var result = await _inner.ValidateRequestedResourcesAsync(request);
        if (!result.Succeeded) return result;

        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext == null) return result;

        var resourceValues = await ReadValuesAsync(httpContext, "resource");
        if (resourceValues == null || resourceValues.Count == 0) return result;

        // 单值/空值非法时不在此吞掉参数校验，留给 authorize/token 入口返回 invalid_target
        if (resourceValues.Count != 1 || string.IsNullOrWhiteSpace(resourceValues[0])) return result;

        var resourceName = resourceValues[0];
        var targetApiResource = (await _resourceStore.GetAllResourcesAsync()).ApiResources.FirstOrDefault(r => r.Name == resourceName && r.Enabled);
        if (targetApiResource == null) return result;

        var isClientCredentials = string.Equals(
            (await ReadValuesAsync(httpContext, "grant_type"))?.FirstOrDefault(), OidcConstants.GrantTypes.ClientCredentials, StringComparison.Ordinal);

        var resourceScopeNames = targetApiResource.Scopes?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var keepScopes = result.Resources.ApiScopes.Where(s => resourceScopeNames.Contains(s.Name)).Select(s => s.Name).ToList();
        var requestedRawScopes = result.ParsedScopes.Select(p => p.ParsedName).ToList();

        if (!NarrowToResourceAndScopes(
                result, targetApiResource, keepScopes, keepIdentityResources: !isClientCredentials, keepOfflineAccess: !isClientCredentials && result.Resources.OfflineAccess))
        {
            foreach (var scope in requestedRawScopes) result.InvalidScopes.Add(scope);
            result.ParsedScopes.Clear();
        }
        return result;
    }

    static async Task<List<string>?> ReadValuesAsync(HttpContext context, string key)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            return context.Request.Query.TryGetValue(key, out var qValues) ? qValues.Where(v => v != null).Select(v => v!).ToList() : null;
        }
        if (context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync();
            return form.TryGetValue(key, out var fValues) ? fValues.Where(v => v != null).Select(v => v!).ToList() : null;
        }
        return null;
    }

    /// <summary>就地裁剪 IS4 ResourceValidationResult（只收窄不放大）；至少保留 1 个业务 API scope 返回 true，否则 false。</summary>
    public static bool NarrowToResourceAndScopes(
        ResourceValidationResult target,
        ApiResource targetApiResource,
        IEnumerable<string> allowedScopeNames,
        bool keepIdentityResources = false,
        bool keepOfflineAccess = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(targetApiResource);
        ArgumentNullException.ThrowIfNull(allowedScopeNames);

        var keepSet = new HashSet<string>(allowedScopeNames.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.Ordinal);

        foreach (var existing in target.Resources.ApiScopes.ToList())
        {
            if (!keepSet.Contains(existing.Name)) target.Resources.ApiScopes.Remove(existing);
        }

        target.Resources.ApiResources.Clear();
        target.Resources.ApiResources.Add(targetApiResource);

        if (!keepIdentityResources) target.Resources.IdentityResources.Clear();
        target.Resources.OfflineAccess = keepOfflineAccess && target.Resources.OfflineAccess;

        foreach (var ps in target.ParsedScopes.ToList())
        {
            var keepIt = keepSet.Contains(ps.ParsedName) || keepSet.Contains(ps.RawValue)
                         || (keepIdentityResources && target.Resources.IdentityResources.Any(ir => ir.Name == ps.ParsedName))
                         || (target.Resources.OfflineAccess && ps.ParsedName == "offline_access");
            if (!keepIt) target.ParsedScopes.Remove(ps);
        }

        return target.Resources.ApiResources.Count == 1
               && target.Resources.ApiScopes.Count > 0
               && target.ParsedScopes.Count > 0;
    }
}

/// <summary>SSO 内共享的 MCP/Agent OAuth 字符串常量。</summary>
internal static class McpTokenConstants
{
    public const string AgentIdClaim = "agent_id";
    public const string PrincipalTypeClaim = "principal_type";
    public const string PrincipalTypeAgent = "agent";

    public const string InvalidTarget = "invalid_target";

    public const string TokenExchangeGrantType = "urn:ietf:params:oauth:grant-type:token-exchange";
    public const string SubjectTokenTypeAccessToken = "urn:ietf:params:oauth:token-type:access_token";
}
