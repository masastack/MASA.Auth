// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Microsoft.AspNetCore.Authentication.Cookies;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

// 命名空间不能叫 Infrastructure.Security：同目录下的 ThirdPartyIdpGrantValidator 用相对写法
// Security.OAuth.Providers 引用 Masa.Auth.Security.OAuth.Providers，会被同名子命名空间抢占而编译失败。
namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

/// <summary>
/// 踢人水位线检查（SSO 门户 Cookie 拦截，挂在 OnValidatePrincipal 管道）。
///
/// 语义：Admin 踢人时写 online:kicked-at:sub:{sub} / online:kicked-at:sid:{sid}
/// （unix 毫秒，不删键，靠 TTL 过期；TTL 由写入方决定，规则见 <see cref="KickWatermark"/>）。比较的是 Cookie 的 IssuedUtc：
/// - ASP.NET Core 的滑动续期会把 IssuedUtc 更新为"最近一次续期时刻"（并非登录时刻），
///   但 OnValidatePrincipal 先于续期执行：被踢后的第一次请求就会被拒绝并 SignOut，
///   旧 Cookie 没有机会再续期，所以"IssuedUtc 早于水位线"仍然精确等价于"被踢前签发/续期的 Cookie"；
/// - 被踢前的所有旧 Cookie（含同用户其他浏览器，经 sub 水位线）持续被拒；
/// - 被踢后重新登录签发的新 Cookie 晚于水位线，自然通过（offline-only，可立即重登）。
/// </summary>
public static class SsoKickWatermark
{
    /// <summary>
    /// 水位线读取的耗时上限（与 Admin 侧 <c>KickWatermarkValidator</c> 同值）：这是每个已认证请求都会走的热路径，
    /// StackExchange.Redis 的默认异步超时是数秒级，Redis 卡顿时不能把每个请求都拖住。超限按读取失败处理（fail-open）。
    /// </summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// IS4 把浏览器会话 id 存在 Cookie 票据的 AuthenticationProperties.Items["session_id"]
    /// （DefaultUserSession.CreateSessionIdAsync），并不会往 principal 上加 "sid" claim；
    /// 这里读 claim 永远是 null，sid 级水位线就等于没生效。
    /// </summary>
    const string SessionIdKey = "session_id";

    /// <summary>
    /// 命中水位线则拒绝 principal 并强制登出。
    /// sid 级（只拒该浏览器）与 sub 级（踢全部时拒该用户所有旧 Cookie）取较晚者，与 Cookie 的签发时刻比较。
    /// </summary>
    public static async Task RejectKickedSessionAsync(CookieValidatePrincipalContext context)
    {
        var sub = context.Principal?.FindFirst("sub")?.Value;
        string? sid = null;
        context.Properties?.Items.TryGetValue(SessionIdKey, out sid);
        if (sub == null && sid == null)
            return;

        // 无法判定签发时刻时按"最早"处理：只要存在水位线就拒绝（fail-closed）。
        // ASP.NET Core 的 Cookie 处理器登录时一定会写入 IssuedUtc，缺失只可能是异常票据；
        // 误伤的代价仅是该用户重新登录一次（新签发的 Cookie 带 IssuedUtc，晚于水位线，自然通过）；
        // 没有水位线时不受影响
        var issuedUtc = context.Properties?.IssuedUtc ?? DateTimeOffset.MinValue;

        bool kicked;
        try
        {
            var db = context.HttpContext.RequestServices
                .GetRequiredService<IConnectionMultiplexer>()
                .GetDatabase();

            kicked = await IsKickedAsync(db, sid, sub, issuedUtc);
        }
        catch (Exception ex)
        {
            // 读不到水位线（Redis 异常 / 超过 ReadTimeout）时 fail-open：不拒绝、不登出。
            // 与令牌侧同一口径——踢人是"尽快下线"的尽力语义，不能因为 Redis 抖动把全体门户用户打成 500 / 集体掉线；
            // 已被 Admin 删除的 refresh 行仍是兜底。fail-closed 只保留给"读得到水位线、但票据缺 IssuedUtc"（见上）。
            context.HttpContext.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(SsoKickWatermark))
                .LogWarning(ex, "Failed to read kick watermark for subject {SubjectId}; treating the cookie as active", sub);
            return;
        }

        if (!kicked)
            return;

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(IdentityServerConstants.DefaultCookieAuthenticationScheme);
    }

    /// <summary>
    /// 一次 MGET 取 sid / sub 两个水位线：这是 SSO 每个已认证请求都会走的热路径，
    /// 两次串行往返会直接叠在请求延迟上（Redis 跨机房时尤其明显）。
    /// 缺的键返回 Null，与"未命中水位线"等价。
    /// </summary>
    static async Task<bool> IsKickedAsync(IDatabase db, string? sid, string? sub, DateTimeOffset issuedUtc)
    {
        var kickedAtMs = await GetKickedAtMsAsync(db, sid, sub);
        return kickedAtMs is long kickedAt && issuedUtc.ToUnixTimeMilliseconds() < kickedAt;
    }

    /// <summary>
    /// 读取适用于 sid / sub 的最近一次踢人时刻（unix 毫秒），没有水位线返回 null。
    /// 读哪些键、多个水位线怎么取（取最晚者）都在 <see cref="KickWatermark"/>（与资源服务共用），这里只负责那一次 MGET。
    /// Cookie 校验与访问令牌校验（<see cref="IKickWatermarkReader"/>）共用这一处读取。
    /// </summary>
    public static async Task<long?> GetKickedAtMsAsync(IDatabase db, string? sid, string? sub)
    {
        var keys = KickWatermark.KeysFor(sid, sub);
        if (keys.Length == 0)
            return null;

        var values = await Task.WhenAll(keys.Select(key => db.StringGetAsync(key))).WaitAsync(ReadTimeout);
        return KickWatermark.Latest(values.Select(value => (string?)value));
    }
}

/// <summary>
/// 读取踢人水位线的抽象，供令牌侧（<c>UserProfileService.IsActiveAsync</c>、令牌端点校验）使用；
/// 抽成接口是为了让令牌校验链路在不启 Redis 的测试里可替换（<see cref="RedisKickWatermarkReader"/> 为生产实现）。
/// </summary>
public interface IKickWatermarkReader
{
    /// <summary>适用于 sid / sub 的最近一次踢人时刻（unix 毫秒），没有则 null。</summary>
    Task<long?> GetKickedAtMsAsync(string? sid, string? sub);
    Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId);
}

public class RedisKickWatermarkReader : IKickWatermarkReader
{
    readonly IConnectionMultiplexer _mux;

    public RedisKickWatermarkReader(IConnectionMultiplexer mux) => _mux = mux;

    public async Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId)
        => await _mux.GetDatabase().KeyExistsAsync(OnlineUserConsts.RevokedClientSessionKey(sub, sid, clientId))
            .WaitAsync(SsoKickWatermark.ReadTimeout);

    public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        => SsoKickWatermark.GetKickedAtMsAsync(_mux.GetDatabase(), sid, sub);
}

/// <summary>
/// 写 sid 级踢人水位线的抽象，供用户主动登出用（<see cref="LogoutSessionTerminator"/>）。
/// 与读取侧 <see cref="IKickWatermarkReader"/> 对称：抽成接口是为了让登出流程在不启 Redis 的测试里可替换。
/// 写入约定与 Admin 踢人（UserKickDomainService）写浏览器 sid 水位线完全一致，读取侧不需要区分来源。
/// </summary>
public interface IKickWatermarkWriter
{
    /// <summary>
    /// 写 <c>online:kicked-at:sid:{sid}</c> = 当前时刻（unix 毫秒），TTL 取 <see cref="OnlineUserConsts.SsoCookieMaxLifetime"/>。
    /// 签发时刻（<c>auth_time</c> / Cookie 的 IssuedUtc）早于它的、属于这个浏览器会话的凭证从此都算已下线。
    /// <para>
    /// 这里是用户自己登出，TTL 只覆盖 Cookie 寿命，不读库追踪客户端的刷新令牌寿命（Admin 的安全类踢人才按库取较大者，
    /// 见 <c>UserKickDomainService</c>）。唯一的缺口：客户端刷新令牌的绝对寿命长于 Cookie，且登出的同一时刻另一个页签恰好在续期，
    /// 这行新写入的续期行可能在水位线过期后重新生效；受影响的只是用户自己的这个会话。
    /// </para>
    /// </summary>
    Task MarkSessionKickedAsync(string sessionId);
}

public class RedisKickWatermarkWriter : IKickWatermarkWriter
{
    readonly IConnectionMultiplexer _mux;

    public RedisKickWatermarkWriter(IConnectionMultiplexer mux)
    {
        _mux = mux;
    }

    public Task MarkSessionKickedAsync(string sessionId)
        => _mux.GetDatabase().StringSetAsync(
            OnlineUserConsts.KickedAtSessionKey(sessionId),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            OnlineUserConsts.SsoCookieMaxLifetime);
}

internal static class LoginRevocation
{
    /// <summary>
    /// 令牌侧判定：该 principal（访问令牌 / refresh_token / 授权码里取出的 subject）是否已被踢。
    /// sid 级与 sub 级水位线、(sub, sid, client) 级撤销标记并发各读一次，交给 <see cref="KickWatermark.IsSessionRevoked"/> 判定
    /// ——sid 级与 sub 级必须分开读：App 会话上的"有 sid 标记即被踢"只看 sid 级标记，不能被 sub 级标记（踢全部）触发。
    /// 缺 <c>auth_time</c> 时只剩不看时间的规则（单客户端撤销、App 会话的 sid 标记）仍能判定，时间比较按未被踢处理。
    /// </summary>
    internal static async Task<bool> IsRevokedAsync(this IKickWatermarkReader reader, ClaimsPrincipal subject, string? sid, string? clientId)
    {
        if (subject.FindFirst("sub")?.Value is not string sub) return false;
        var session = sid == null ? Task.FromResult<long?>(null) : reader.GetKickedAtMsAsync(sid, null);
        var subjectLevel = reader.GetKickedAtMsAsync(null, sub);
        var client = sid == null || clientId == null ? Task.FromResult(false) : reader.IsClientRevokedAsync(sub, sid, clientId);
        await Task.WhenAll(session, subjectLevel, client);
        return KickWatermark.IsSessionRevoked(await client, sid, await session, await subjectLevel,
            long.TryParse(subject.FindFirst("auth_time")?.Value, out var t) ? t : null);
    }
}
