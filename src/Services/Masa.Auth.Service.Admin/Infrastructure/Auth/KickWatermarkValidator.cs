// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using StackExchange.Redis;
using System.Security.Claims;

namespace Masa.Auth.Service.Admin.Infrastructure.Auth;

/// <summary>踢人水位线检查的日志类别标记。</summary>
internal sealed class KickWatermarkLog
{
}

/// <summary>
/// JWT 访问令牌的踢人水位线校验（资源侧"每请求校验"）：
/// 本地验签成功后，把令牌的 <c>sub</c> / <c>sid</c> / <c>auth_time</c> 与 Admin 踢人时写下的
/// <c>online:kicked-at:*</c> 水位线比对（并发的单键读取，cluster 安全，同 Redis 实例），命中即 401。
/// 公式与 SSO 的 <c>UserProfileService.IsActiveAsync</c> 同源（<see cref="KickWatermark"/>，Contracts 单一来源）。
///
/// 为什么需要：资源服务只验 JWT 签名不经 IS4，被踢用户的 AT 在剩余寿命内仍可用；
/// 接上本检查后"操作中的被踢用户"下一次 API 调用即 401，探测心跳（SSO 的 <c>GET /session/status</c>，见 docs/sso-online-user-kick.md 第 3 节）只负责空闲会话。
///
/// fail-open（与 SSO 钩子一致）：缺 <c>sub</c> / <c>auth_time</c>、Redis 异常、读取超过 <see cref="ReadTimeout"/> 都放行——
/// 踢人是"尽快下线"的尽力语义，不能因水位线读取失败或变慢让 API 整体不可用；
/// 已删的 refresh 行与被拒的门户 Cookie 仍是兜底。
/// </summary>
internal static class KickWatermarkValidator
{
    /// <summary>
    /// 水位线读取的耗时上限。这是每个已认证请求都会走的热路径，而 StackExchange.Redis 的默认异步超时是 5 秒：
    /// Redis 卡顿时若不设上限，每个 API 请求都会被拖慢到数秒。超限按读取失败处理（放行并记 Warning）。
    /// 正常 MGET 在内网是亚毫秒级，300 毫秒已留足余量。
    /// </summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// 从验签后的 principal 读判定所需的三个 claim。
    /// <c>MapInboundClaims=false</c>（本文件与 introspection 的取值口径一致）→ claim 原名透传：
    /// <c>sub</c> / <c>sid</c> / <c>auth_time</c>。缺 <c>sid</c> 只影响"踢整浏览器"的精度（踢全部仍能命中）。
    /// </summary>
    public static (string? Sub, string? Sid, long? AuthTimeSeconds) ReadKickClaims(ClaimsPrincipal principal)
    {
        var sub = principal.FindFirst("sub")?.Value;
        var sid = principal.FindFirst("sid")?.Value;
        var authTimeText = principal.FindFirst("auth_time")?.Value;
        long? authTimeSeconds = null;
        if (long.TryParse(authTimeText, out var parsed))
        {
            authTimeSeconds = parsed;
        }

        return (sub, sid, authTimeSeconds);
    }

    /// <summary>
    /// 并发读 sid 级、sub 级水位线与 (sub, sid, client) 级撤销标记（各一次单键读取，与 SSO 侧 <c>IKickWatermarkReader</c> 同语义），
    /// 交给 <see cref="KickWatermark.IsSessionRevoked"/> 判定。读取失败或超时一律放行。
    /// </summary>
    public static async Task<bool> IsKickedAsync(
        IConnectionMultiplexer mux, string? sid, string? sub, long? authTimeSeconds, ILogger logger, string? clientId = null)
    {
        if (string.IsNullOrEmpty(sub))
        {
            return false; // 无法判定：fail-open
        }

        var scoped = !string.IsNullOrEmpty(sid) && !string.IsNullOrEmpty(clientId);
        try
        {
            var db = mux.GetDatabase();
            Task<RedisValue> Read(string? key) => key == null ? Task.FromResult(RedisValue.Null) : db.StringGetAsync(key);
            var values = await Task.WhenAll(Read(sid == null ? null : OnlineUserConsts.KickedAtSessionKey(sid)),
                Read(OnlineUserConsts.KickedAtSubjectKey(sub)),
                Read(scoped ? OnlineUserConsts.RevokedClientSessionKey(sub, sid!, clientId!) : null)).WaitAsync(ReadTimeout);
            if (KickWatermark.IsSessionRevoked(values[2].HasValue, sid, (long?)values[0], (long?)values[1], authTimeSeconds))
            {
                logger.LogInformation(
                    "Access token of subject {SubjectId} (sid {SessionId}, auth_time {AuthTime}) revoked",
                    sub ?? "<none>", sid ?? "<none>", authTimeSeconds);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read kick watermark for subject {SubjectId}; treating the token as active", sub);
            return false;
        }
    }
}
