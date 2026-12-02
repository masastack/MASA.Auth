// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Globalization;

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

/// <summary>
/// 踢人水位线判定——**唯一来源**，供两侧共用：
/// - SSO：<c>UserProfileService.IsActiveAsync</c>（IS4 校验 userinfo / introspection / 探测端点 / actor_token 的钩子），
///   以及门户 Cookie 的水位线读取（<c>SsoKickWatermark</c>）；
/// - 各资源服务（Admin 为参考实现）：<c>MixedBearerAuthentication</c> 的 JWT 每请求校验。
/// 两侧必须永远同判据：判定漂移会造成"探测说被踢、API 还能调"或反向的不一致。
///
/// 一次判定分三步：<see cref="KeysFor"/>（该读哪些键）→ 调用方一次 MGET →
/// <see cref="Latest"/>（取最晚的水位线）→ <see cref="IsKicked"/>（与令牌登录时刻比较）；
/// 令牌侧还要叠加单客户端撤销与 App 会话规则，完整公式是 <see cref="IsSessionRevoked"/>。
/// 只用字符串和数值，Contracts 不引用 Redis：MGET 由各侧用自己的 Redis 客户端完成。
/// 键的格式是 Admin（写）与各读取方之间的线上协议，见 <see cref="OnlineUserConsts.KickedAtSubjectKey"/>
/// 与 <see cref="OnlineUserConsts.KickedAtSessionKey"/>，不能改。
///
/// 语义（ASVS 7.4.1 / Keycloak not-before 的同类做法）：踢全部只写一个"该用户 sub 级水位线"，
/// 令牌的 <c>auth_time</c>（秒，登录时刻，refresh 续期不变）早于水位线（unix 毫秒）即被踢；
/// 门户 Cookie 用签发时刻 <c>IssuedUtc</c> 比较，同构。水位线不绑定任何登录态，也就没有"重新绑定"一步：
/// 被踢后重新登录得到的令牌 <c>auth_time</c> 晚于水位线，自然通过。
/// 精度：<c>auth_time</c> 只到秒，水位线折算成秒（向下取整）后比较——踢人同一秒内重新登录按"未被踢"处理，
/// 宁可放过同一秒内的极小窗口，也不误伤刚重登的用户。
/// 前提：各服务器时钟同步（NTP）；水位线 TTL 不短于仍可能被拿来续期的最长凭证寿命——SSO Cookie 最长寿命
/// （<see cref="OnlineUserConsts.SsoCookieMaxLifetime"/>）与库里客户端刷新令牌绝对寿命中较大的一个，否则水位线先过期，
/// 被踢的旧凭证会重新生效。Admin 踢人时按库现算（有"滑动 + 绝对寿命 0"的客户端，即刷新令牌永不过期时不设 TTL）；
/// 用户自己登出只用 Cookie 寿命。
/// 缺 <c>auth_time</c> / 无水位线 → 未被踢（fail-open）：令牌侧无法判定时宁可放行，
/// 已被 Admin 删除的 refresh 行与被拒的门户 Cookie 仍是兜底。
/// </summary>
public static class KickWatermark
{
    /// <summary>
    /// 令牌侧（访问令牌 / refresh_token / 授权码）的完整判定，SSO 与各资源服务共用。任一成立即视为被踢：
    /// 1. <paramref name="clientRevoked"/>：(sub, sid, client) 级撤销标记存在——只踢某个浏览器会话里的某个客户端，
    ///    不看时间，同一秒内重新登录也不会被误判；
    /// 2. App 会话（sid 是服务端分配的 <c>app:</c> 形式，每次登录唯一）上存在 sid 级标记：该登录被单独踢过，
    ///    有标记即被踢，不比较时间，不受 <c>auth_time</c> 只到秒的精度影响。**只看 sid 级标记**：
    ///    sub 级标记（踢全部）的含义是"早于该时刻的登录失效"，不能让它把之后新签发的 App 会话也一并拦下；
    /// 3. sid 级与 sub 级水位线取较晚者，晚于令牌的 <c>auth_time</c>（<see cref="IsKicked"/>）。
    /// 两个水位线必须分开传入（调用方各读各的键），合并成一个值就分不出 2 里的 sid 级标记了。
    /// </summary>
    public static bool IsSessionRevoked(bool clientRevoked, string? sid, long? sessionKickedAtMs,
        long? subjectKickedAtMs, long? authTimeSeconds) =>
        clientRevoked
        || (OnlineUserConsts.IsAppSession(sid) && sessionKickedAtMs.HasValue)
        || IsKicked(Later(sessionKickedAtMs, subjectKickedAtMs), authTimeSeconds);

    static long? Later(long? first, long? second) =>
        first is null ? second : second is null ? first : Math.Max(first.Value, second.Value);

    /// <summary>
    /// 判定一个 sid / sub 需要读取的水位线键：sid 级在前、sub 级在后，缺哪个就不含哪个
    /// （两个都缺返回空数组，调用方应直接视为"没有水位线"，不必访问 Redis）。
    /// 调用方用一次 MGET 取回全部键：这是每个已认证请求都会走的热路径，不要逐个读。
    /// </summary>
    public static string[] KeysFor(string? sid, string? sub)
    {
        var keys = new List<string>(2);
        if (sid != null)
        {
            keys.Add(OnlineUserConsts.KickedAtSessionKey(sid));
        }

        if (sub != null)
        {
            keys.Add(OnlineUserConsts.KickedAtSubjectKey(sub));
        }

        return keys.ToArray();
    }

    /// <summary>
    /// 从 MGET 取回的原始值里取最晚的水位线（unix 毫秒）。缺的键（null）与无法解析的值都忽略，
    /// 一个有效值都没有返回 null（等价于"没有水位线"）。
    /// 多个水位线取最大值：任何一个晚于被检对象的签发/登录时刻，就等价于"被踢"。
    /// </summary>
    public static long? Latest(IEnumerable<string?> rawValues)
    {
        long? latest = null;
        foreach (var raw in rawValues)
        {
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kickedAtMs)
                && (latest == null || kickedAtMs > latest))
            {
                latest = kickedAtMs;
            }
        }

        return latest;
    }

    /// <summary>水位线（unix 毫秒）是否晚于令牌的登录时刻（unix 秒）。</summary>
    public static bool IsKicked(long? kickedAtMs, long? authTimeSeconds)
        => kickedAtMs is long kickedAt && authTimeSeconds is long authTime && authTime < kickedAt / 1000;
}
