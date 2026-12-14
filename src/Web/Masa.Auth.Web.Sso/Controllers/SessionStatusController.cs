// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Web.Sso.Controllers;

/// <summary>
/// 会话状态探测端点（被踢探测心跳）：前端（Stack.Components 的 SessionRevocationWatcher）用本人访问令牌低频轮询，
/// 得知"自己的会话是否已被 Admin 踢下线"，命中后在本地清态并回到登录页。
///
/// 为什么不用 /connect/userinfo 探测：userinfo 每次都会经 GetProfileDataAsync 打一次 Admin 的
/// profile RPC（GetClaimValuesAsync，且该调用无异常保护，Admin 抖动时 userinfo 直接 500）。
/// 探测是全家桶每个打开的 UI 标签页都会跑的长期心跳，把纯探测流量灌进权限核心服务、
/// 并让探测可用性依赖 Admin，都是不必要的。本端点的依赖链最短：JWT 验签 + 一次 Redis MGET，零 Admin 调用。
///
/// 判定不在这里：它只是 ITokenValidator.ValidateAccessTokenAsync 的一层薄封装，
/// "是否被踢"的唯一事实来源是 UserProfileService.IsActiveAsync（IS4 校验 JWT 访问令牌成功后
/// 回调该钩子，命中踢人水位线则判 invalid_token）。userinfo / introspection / 本端点 / token-exchange
/// 校验 actor_token 走的是同一个钩子，判定永远同源。
///
/// 与 userinfo 的分工：本端点是探测心跳（轻、无资料装配）；userinfo 是业务资料端点（完整 profile）。
///
/// 路径有意不在 /connect/ 下：/connect/ 是 OIDC 协议端点命名空间，本端点是自定义契约。
/// 跨域：SSO 自身在 Release 下不处理 CORS（Program.cs 只有 #if DEBUG 的 AllowAllOrigins 全放行），
/// 浏览器跨域调用本端点（带 Authorization 头，必先预检）要靠网关放行，且网关规则须覆盖本路径（它不在 /connect/ 下），
/// 预检验证清单见 docs/sso-online-user-kick.md。
/// 这个路径同时是与 Stack.Components（SessionRevocationWatcher.SessionStatusPath）之间的契约，两边必须一起改。
///
/// 安全：只回答"调用方自己的令牌是否仍有效"，不接收任何 sub / sid 参数，没有枚举他人会话的面；
/// 令牌无效、过期、被踢一律以 200 + active:false 返回（不用 401），便于跨域的浏览器脚本读取响应体
/// （跨域的 401 在网关层是否带 CORS 头不受本服务控制）。
/// </summary>
[Microsoft.AspNetCore.Mvc.Route(SessionStatusController.Path)]
[AllowAnonymous]
public class SessionStatusController : ControllerBase
{
    /// <summary>路由；与 Stack.Components 的 SessionRevocationWatcher.SessionStatusPath 是同一个字面量（跨仓库契约）。</summary>
    public const string Path = "/session/status";

    readonly ITokenValidator _tokenValidator;

    public SessionStatusController(ITokenValidator tokenValidator)
    {
        _tokenValidator = tokenValidator;
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        // 结果随令牌与水位线变化，任何中间层都不能缓存
        Response.Headers.CacheControl = "no-store";

        var token = ExtractBearerToken(Request.Headers.Authorization.ToString());
        if (token == null)
        {
            return BadRequest(new SessionStatusResponse(false, "invalid_request"));
        }

        var result = await _tokenValidator.ValidateAccessTokenAsync(token);
        return Ok(result.IsError
            ? new SessionStatusResponse(false, result.Error ?? OidcConstants.ProtectedResourceErrors.InvalidToken)
            : new SessionStatusResponse(true, null));
    }

    /// <summary>取 <c>Authorization: Bearer xxx</c> 里的令牌；缺失/格式不对/空令牌返回 null。</summary>
    public static string? ExtractBearerToken(string? authorizationHeader)
    {
        const string prefix = "Bearer ";
        if (string.IsNullOrWhiteSpace(authorizationHeader)
            || !authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorizationHeader[prefix.Length..].Trim();
        return token.Length == 0 ? null : token;
    }
}

/// <summary>
/// <c>active=true</c>：令牌有效且其会话未被踢；
/// <c>active=false</c> 时 <c>error</c> 为 IS4 的错误码——<c>invalid_token</c>（被踢/验签失败/客户端被禁用）、
/// <c>expired_token</c>（访问令牌已过期：过期不等于被踢，前端忽略它，由自身的令牌续期处理）、
/// <c>invalid_request</c>（缺少 Bearer 头）。
/// active 字段语义与 RFC 7662 introspection 对齐，但本端点面向本人浏览器心跳、不做 client 认证。
/// </summary>
public sealed record SessionStatusResponse(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);
