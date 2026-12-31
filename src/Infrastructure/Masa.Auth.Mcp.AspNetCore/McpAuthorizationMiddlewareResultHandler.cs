// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// 装饰宿主已有的 <see cref="IAuthorizationMiddlewareResultHandler"/>：
/// 当失败的是本 SDK 的 MCP 端点策略（<see cref="McpResourceAccessRequirement"/>）且用户已认证（说明缺少端点准入 scope）时，
/// 按 RFC 6750 / RFC 9728 输出 HTTP 403 <c>insufficient_scope</c> 与绝对 PRM 地址（不拼全量 scope，避免把“任一 scope 即可”误述为全部必需）；
/// 其余请求一律交给 inner 处理，不影响业务服务自己的普通 API 授权处理器。
/// </summary>
public sealed class McpAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    readonly IAuthorizationMiddlewareResultHandler _inner;

    public McpAuthorizationMiddlewareResultHandler(IAuthorizationMiddlewareResultHandler inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        var requirement = policy.Requirements.OfType<McpResourceAccessRequirement>().FirstOrDefault();
        if (authorizeResult.Forbidden && context.User.Identity?.IsAuthenticated == true && requirement != null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers["WWW-Authenticate"] = McpAuthResponses.BuildInsufficientScopeHeader(
                McpAuthResponses.BuildResourceMetadataUri(context.Request));
            return;
        }

        await _inner.HandleAsync(next, context, policy, authorizeResult);
    }
}
