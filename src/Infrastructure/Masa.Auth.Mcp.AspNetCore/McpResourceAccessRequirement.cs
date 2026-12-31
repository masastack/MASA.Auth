// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Microsoft.AspNetCore.Authorization;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// MCP 端点授权要求：请求已认证的前提下，token 至少包含本 MCP 资源声明的一个 scope。
/// 用自定义 Requirement 类型而非匿名断言，便于 <see cref="McpAuthorizationMiddlewareResultHandler"/> 精确识别本 SDK 的策略并输出 403 挑战头。
/// </summary>
public sealed class McpResourceAccessRequirement : IAuthorizationRequirement
{
    public McpResourceAccessRequirement(IReadOnlyCollection<string> scopes)
    {
        Scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    }

    public IReadOnlyCollection<string> Scopes { get; }
}

/// <summary>判定 <see cref="McpResourceAccessRequirement"/>：token 带任一声明 scope 即通过。</summary>
public sealed class McpResourceAccessAuthorizationHandler : AuthorizationHandler<McpResourceAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, McpResourceAccessRequirement requirement)
    {
        if (McpAuthResponses.HasAnyScope(context.User, requirement.Scopes))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
