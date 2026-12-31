// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// OAuth / SSO 共享的 claim 名常量（与 SSO <c>McpTokenConstants</c> 的私有 claim 约定对齐；为保持 SDK 零 ProjectReference 在内部收口，避免各文件散落字面量漂移）。
/// </summary>
internal static class McpClaimNames
{
    public const string Sub = "sub";
    public const string ClientId = "client_id";
    public const string AgentId = "agent_id";
    public const string PrincipalType = "principal_type";
    public const string Actor = "act";
    public const string JwtId = "jti";
    public const string Audience = "aud";
    public const string Scope = "scope";
    public const string AgentPrincipalType = "agent";
}

/// <summary>
/// MCP 401/403 挑战头与 scope claim 读取的工具，以及普通 Bearer 通道对 MCP 专属令牌的隔离判定。
/// 与 RFC 6750 / RFC 9728 一致：缺 scope 返回 <c>insufficient_scope</c> 并携带绝对 PRM 地址（供客户端 Step-Up 换票）。
/// </summary>
public static class McpAuthResponses
{
    /// <summary>RFC 9728 受保护资源元数据（PRM）根路径。PRM 描述的是受保护资源本身，因此由资源服务器（本 SDK 宿主）托管，而非授权服务器 SSO。</summary>
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource";

    /// <summary>按当前请求（含 PathBase）构造 PRM 的绝对 URL，与 MCP SDK 401 challenge 中的 resource_metadata 绝对地址口径一致。</summary>
    public static string BuildResourceMetadataUri(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}{ResourceMetadataPath}";
    }

    /// <summary>
    /// 构造 RFC 6750 <c>insufficient_scope</c> 挑战头。仅工具级缺失 scope 传 <paramref name="scopes"/>（精确缺失集合）；
    /// 端点级准入（任一 scope 即可）传 null，避免空格分隔的全量 scope 被客户端误解为全部必需。
    /// </summary>
    public static string BuildInsufficientScopeHeader(string resourceMetadataUri, IEnumerable<string>? scopes = null)
    {
        ArgumentNullException.ThrowIfNull(resourceMetadataUri);
        var scopeList = scopes?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var scopePart = scopeList is { Count: > 0 } ? $", scope=\"{string.Join(' ', scopeList)}\"" : "";
        return $"Bearer error=\"insufficient_scope\"{scopePart}, resource_metadata=\"{resourceMetadataUri}\"";
    }

    public static bool HasScope(ClaimsPrincipal? user, string requiredScope) =>
        user != null && ReadScopes(user).Contains(requiredScope, StringComparer.Ordinal);

    public static bool HasAnyScope(ClaimsPrincipal? user, IEnumerable<string> scopes)
    {
        if (user == null || scopes == null) return false;
        var scopeSet = scopes.ToHashSet(StringComparer.Ordinal);
        return scopeSet.Count > 0 && ReadScopes(user).Any(scopeSet.Contains);
    }

    /// <summary>
    /// 判断令牌是否属于 MCP 资源/Agent 专用令牌（<c>aud</c> 命中 MCP canonical URI，或带 <c>agent_id</c> / <c>principal_type=agent</c>）。
    /// 业务服务可在自己的普通 Bearer API 上拒绝此类令牌，防止绕过严格 audience 校验访问普通 REST 接口。
    /// </summary>
    public static bool IsMcpRestrictedToken(ClaimsPrincipal? principal, string mcpCanonicalUri)
    {
        if (principal == null) return false;
        var hasMcpAudience = principal.FindAll(McpClaimNames.Audience).Any(c => string.Equals(c.Value, mcpCanonicalUri, StringComparison.Ordinal));
        var isAgentToken = principal.FindFirst(McpClaimNames.AgentId) != null ||
                           principal.FindFirst(McpClaimNames.PrincipalType)?.Value == McpClaimNames.AgentPrincipalType;
        return hasMcpAudience || isAgentToken;
    }

    internal static IEnumerable<string> ReadScopes(ClaimsPrincipal user) =>
        user.FindAll(McpClaimNames.Scope)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
