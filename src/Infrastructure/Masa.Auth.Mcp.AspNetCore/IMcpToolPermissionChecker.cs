// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Claims;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>MCP 工具 RBAC 权限判定结果（与 OAuth token scope 校验互补：scope 决定客户端被授了哪些能力，RBAC 决定当前主体是否有权限）。</summary>
public sealed record McpPermissionDecision(bool Allowed, string? Reason)
{
    public static McpPermissionDecision Allow { get; } = new(true, null);

    public static McpPermissionDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// MCP 工具的主体 RBAC 权限检查器（可选插件）：仅在宿主向 DI 注册该接口实现时，于 OAuth scope 校验通过后调用；
/// 未注册时 SDK 只做 OAuth token scope 校验。业务方可自行决定实现方式（本地内存判定、IAuthClient、HTTP 调 PDP 等）。
/// </summary>
public interface IMcpToolPermissionChecker
{
    /// <summary>校验令牌主体是否有权限调用需要 <paramref name="requiredScope"/> 的工具。任何查询/网络异常都应 fail-closed 返回拒绝。</summary>
    Task<McpPermissionDecision> CheckAsync(ClaimsPrincipal user, string requiredScope, CancellationToken cancellationToken = default);
}
