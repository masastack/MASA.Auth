// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// MCP 工具入口的 OAuth scope 守卫（纵深防御）：工具方法入口在执行业务前调用，即使绕过前置中间件直接调用工具也不会漏检 scope。
/// </summary>
public static class McpToolScope
{
    public static void RequireScope(IHttpContextAccessor httpContextAccessor, string requiredScope)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        RequireScope(httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(), requiredScope);
    }

    public static void RequireScope(ClaimsPrincipal user, string requiredScope)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            throw new UnauthorizedAccessException("MCP 工具调用需要有效的访问令牌。");
        }

        if (!McpAuthResponses.HasScope(user, requiredScope))
        {
            throw new UnauthorizedAccessException($"当前访问令牌缺少调用该工具所需的 scope：{requiredScope}");
        }
    }
}
