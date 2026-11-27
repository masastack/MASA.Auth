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
/// （unix 毫秒，TTL 30 天，不删键）。比较的是 Cookie 的 IssuedUtc：
/// - ASP.NET Core 的滑动续期会把 IssuedUtc 更新为"最近一次续期时刻"（并非登录时刻），
///   但 OnValidatePrincipal 先于续期执行：被踢后的第一次请求就会被拒绝并 SignOut，
///   旧 Cookie 没有机会再续期，所以"IssuedUtc 早于水位线"仍然精确等价于"被踢前签发/续期的 Cookie"；
/// - 被踢前的所有旧 Cookie（含同用户其他浏览器，经 sub 水位线）持续被拒；
/// - 被踢后重新登录签发的新 Cookie 晚于水位线，自然通过（offline-only，可立即重登）。
/// </summary>
public static class SsoKickWatermark
{
    /// <summary>
    /// IS4 把浏览器会话 id 存在 Cookie 票据的 AuthenticationProperties.Items["session_id"]
    /// （DefaultUserSession.CreateSessionIdAsync），并不会往 principal 上加 "sid" claim；
    /// 这里读 claim 永远是 null，sid 级水位线就等于没生效。
    /// </summary>
    const string SessionIdKey = "session_id";

    /// <summary>
    /// 命中水位线则拒绝 principal 并强制登出。
    /// sid 级优先（只拒该浏览器），sub 级兜底（踢全部时拒该用户所有旧 Cookie）。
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

        var db = context.HttpContext.RequestServices
            .GetRequiredService<IConnectionMultiplexer>()
            .GetDatabase();

        var reader = context.HttpContext.RequestServices.GetRequiredService<IKickWatermarkReader>();
        var bound = context.Principal?.FindFirst(KickWatermark.GenerationClaim)?.Value;
        var current = sub == null ? null : await reader.GetGenerationAsync(sub);
        if (!KickWatermark.GenerationChanged(bound, current) && !await IsKickedAsync(db, sid, null, issuedUtc))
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

        var values = await Task.WhenAll(keys.Select(key => db.StringGetAsync(key)));
        return KickWatermark.Latest(values.Select(value => (string?)value));
    }
}

/// <summary>
/// 读取踢人水位线的抽象，供 <c>UserProfileService.IsActiveAsync</c> 使用；
/// 抽成接口是为了让令牌校验链路在不启 Redis 的测试里可替换（<see cref="RedisKickWatermarkReader"/> 为生产实现）。
/// </summary>
public interface IKickWatermarkReader
{
    Task<string?> GetGenerationAsync(string sub);
    /// <summary>适用于 sid / sub 的最近一次踢人时刻（unix 毫秒），没有则 null。</summary>
    Task<long?> GetKickedAtMsAsync(string? sid, string? sub);
    Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId);
}

public class RedisKickWatermarkReader : IKickWatermarkReader
{
    readonly IConnectionMultiplexer _mux;

    public RedisKickWatermarkReader(IConnectionMultiplexer mux) => _mux = mux;

    public async Task<string?> GetGenerationAsync(string sub) => (string?)await _mux.GetDatabase().StringGetAsync(KickWatermark.GenerationKey(sub));

    public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId)
        => _mux.GetDatabase().KeyExistsAsync(OnlineUserConsts.RevokedClientSessionKey(sub, sid, clientId));

    public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        => SsoKickWatermark.GetKickedAtMsAsync(_mux.GetDatabase(), sid, sub);
}

internal static class LoginRevocation
{
    internal static async Task BindLoginGenerationAsync(this HttpContext http, IdentityServerUser user)
    {
        var current = await http.RequestServices.GetRequiredService<IKickWatermarkReader>().GetGenerationAsync(user.SubjectId);
        foreach (var claim in user.AdditionalClaims.Where(c => c.Type == KickWatermark.GenerationClaim).ToArray())
            user.AdditionalClaims.Remove(claim);
        user.AdditionalClaims.Add(new Claim(KickWatermark.GenerationClaim, current ?? KickWatermark.InitialGeneration));
    }

    internal static async Task<bool> IsRevokedAsync(this IKickWatermarkReader reader, ClaimsPrincipal subject, string? sid, string? clientId)
    {
        if (subject.FindFirst("sub")?.Value is not string sub) return false;
        var current = reader.GetGenerationAsync(sub);
        var session = sid == null ? Task.FromResult<long?>(null) : reader.GetKickedAtMsAsync(sid, null);
        var client = sid == null || clientId == null ? Task.FromResult(false) : reader.IsClientRevokedAsync(sub, sid, clientId);
        await Task.WhenAll(current, session, client);
        return KickWatermark.IsSessionRevoked(await client, sid, await session,
            long.TryParse(subject.FindFirst("auth_time")?.Value, out var t) ? t : null,
            subject.FindFirst(KickWatermark.GenerationClaim)?.Value, await current);
    }

    internal static async Task BindAsync(this IKickWatermarkReader reader, ClaimsPrincipal principal)
    {
        if (principal.FindFirst("sub")?.Value is not string sub || principal.Identity is not ClaimsIdentity identity) return;
        foreach (var id in principal.Identities)
            foreach (var claim in id.FindAll(KickWatermark.GenerationClaim).ToArray()) id.RemoveClaim(claim);
        identity.AddClaim(new Claim(KickWatermark.GenerationClaim, await reader.GetGenerationAsync(sub) ?? KickWatermark.InitialGeneration));
    }
}
