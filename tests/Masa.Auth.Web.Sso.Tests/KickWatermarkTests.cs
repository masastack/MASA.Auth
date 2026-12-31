// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4;
using IdentityServer4.Configuration;
using IdentityServer4.Models;
using IdentityServer4.Services;
using IdentityServer4.Validation;
using IdentityServer4.ResponseHandling;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Auth.Web.Sso.Infrastructure.Services;
using Masa.BuildingBlocks.Caching;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using System.Reflection;
using System.Security.Claims;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 踢人水位线：Contracts 里与资源服务共用的判定（<see cref="KickWatermark"/>：公式、键、取值）、
/// 访问令牌判定（<c>UserProfileService.IsActiveAsync</c>）以及被拒 Cookie 场景下 <see cref="ClientUserSession"/> 不抛异常。
/// 令牌经真实 IS4 校验链路的行为见 <see cref="Is4PipelineTests"/>。
/// </summary>
public class KickWatermarkTests
{
    // ---------------------------------------------------------------- 共用判定（Contracts 的 KickWatermark）

    [Theory]
    [InlineData(null, 100L, false)]       // 没有水位线
    [InlineData(200_000L, null, false)]   // 缺 auth_time：无法判定，fail-open
    [InlineData(200_000L, 199L, true)]    // 登录于踢人之前 → 被踢
    [InlineData(200_000L, 200L, false)]   // 同一秒：按未被踢，避免误伤刚重登的用户
    [InlineData(200_999L, 200L, false)]   // 同一秒内的毫秒：同上
    [InlineData(200_000L, 201L, false)]   // 踢人之后重登 → 不被判成被踢
    public void IsKicked_compares_auth_time_in_seconds_against_the_watermark(
        long? kickedAtMs, long? authTimeSeconds, bool expected)
        => Assert.Equal(expected, KickWatermark.IsKicked(kickedAtMs, authTimeSeconds));

    // 键格式是 Admin（写）与各读取方之间的线上协议：这里写死字面量，改动前缀会立刻失败
    [Theory]
    [InlineData("sid-1", "user-1", new[] { "online:kicked-at:sid:sid-1", "online:kicked-at:sub:user-1" })]
    [InlineData("sid-1", null, new[] { "online:kicked-at:sid:sid-1" })]
    [InlineData(null, "user-1", new[] { "online:kicked-at:sub:user-1" })]
    [InlineData(null, null, new string[0])]
    public void KeysFor_lists_the_sid_key_before_the_sub_key_and_skips_the_missing_ones(
        string? sid, string? sub, string[] expected)
        => Assert.Equal(expected, KickWatermark.KeysFor(sid, sub));

    [Theory]
    [InlineData(new string[0], null)]                              // 没有任何值
    [InlineData(new string?[] { null, null }, null)]               // MGET 里键都不存在
    [InlineData(new[] { "100" }, 100L)]
    [InlineData(new[] { "100", "300" }, 300L)]                     // 取较晚者
    [InlineData(new[] { "300", "100" }, 300L)]                     // 与顺序无关
    [InlineData(new string?[] { null, "100" }, 100L)]              // 缺的键不影响另一个
    [InlineData(new[] { "not-a-number", "100" }, 100L)]            // 无法解析的值被忽略
    [InlineData(new[] { "not-a-number", "" }, null)]               // 都无效 → 视为没有水位线
    public void Latest_takes_the_newest_valid_watermark_and_ignores_missing_or_malformed_values(
        string?[] rawValues, long? expected)
        => Assert.Equal(expected, KickWatermark.Latest(rawValues));

    // ---------------------------------------------------------------- 令牌侧完整判定（单客户端撤销 + App 会话规则 + sid / sub 水位线取较晚者）

    [Theory]
    [InlineData(true, "browser", null, null, 300L, true)]           // 单客户端撤销：不看时间
    [InlineData(false, "browser", null, null, 100L, false)]         // 没有任何标记
    [InlineData(false, "browser", 200_000L, null, 199L, true)]      // sid 级水位线晚于登录
    [InlineData(false, "browser", 200_000L, null, 200L, false)]     // 同一秒：按未被踢
    [InlineData(false, "browser", null, 200_000L, 199L, true)]      // sub 级水位线（踢全部）
    [InlineData(false, null, null, 200_000L, 199L, true)]           // 没有 sid 的旧令牌：sub 级照样命中
    [InlineData(false, "browser", 100_000L, 500_000L, 300L, true)]  // 取较晚者：sub 级更晚
    [InlineData(false, "browser", 500_000L, 100_000L, 300L, true)]  // 取较晚者：sid 级更晚
    [InlineData(false, "browser", 100_000L, 200_000L, 300L, false)] // 两个都早于登录
    [InlineData(false, "app:one", 200_999L, null, 999L, true)]      // App 会话有 sid 级标记即被踢，不比较时间
    [InlineData(false, "app:one", null, 200_000L, 200L, false)]     // sub 级标记不触发 App 规则：同一秒重登不被误伤
    [InlineData(false, "app:one", null, 200_000L, 201L, false)]     // 踢全部之后新登录的 App 会话照常通过
    [InlineData(false, "app:one", null, 200_000L, 199L, true)]      // 但早于 sub 级水位线的 App 登录仍被踢
    [InlineData(false, "browser", 200_000L, null, null, false)]     // 缺 auth_time：时间比较 fail-open
    [InlineData(false, "app:one", 200_000L, null, null, true)]      // 缺 auth_time 时 App 的 sid 标记规则照样生效（不看时间）
    public void IsSessionRevoked_combines_the_client_marker_the_app_rule_and_the_later_of_both_watermarks(
        bool clientRevoked, string? sid, long? sessionKickedAtMs, long? subjectKickedAtMs, long? authTimeSeconds, bool expected)
        => Assert.Equal(expected, KickWatermark.IsSessionRevoked(
            clientRevoked, sid, sessionKickedAtMs, subjectKickedAtMs, authTimeSeconds));

    // ---------------------------------------------------------------- IsActiveAsync 钩子

    [Fact]
    public async Task Only_access_token_validation_consults_the_watermark()
    {
        // authorize / refresh / 授权码等 caller 必须放行：被踢会话的续期由"refresh 行已删"保证，登录流程不能被它卡住
        var service = NewService(new FakeReader((_, _) => long.MaxValue));

        foreach (var caller in new[]
                 {
                     IdentityServerConstants.ProfileIsActiveCallers.AuthorizeEndpoint,
                     IdentityServerConstants.ProfileIsActiveCallers.RefreshTokenValidation,
                     IdentityServerConstants.ProfileIsActiveCallers.AuthorizationCodeValidation,
                     IdentityServerConstants.ProfileIsActiveCallers.ResourceOwnerValidation,
                 })
        {
            var context = Context(caller);
            await service.IsActiveAsync(context);
            Assert.True(context.IsActive, caller);
        }
    }

    [Fact]
    public async Task Token_issued_before_the_subject_kick_is_inactive()
    {
        var service = NewService(new FakeReader((_, _) => 2_000_000L));
        var context = Context(AccessTokenValidation, sid: "browser", authTime: 1_000);

        await service.IsActiveAsync(context);

        Assert.False(context.IsActive);
    }

    [Fact]
    public async Task Token_issued_after_the_kick_is_active()
    {
        var service = NewService(new FakeReader((_, _) => 2_000_000L));
        var context = Context(AccessTokenValidation, authTime: 2_001);

        await service.IsActiveAsync(context);

        Assert.True(context.IsActive);
    }

    [Fact]
    public async Task Sid_level_and_subject_level_watermarks_are_read_separately()
    {
        // 两个水位线必须分开读：App 会话上"有 sid 标记即被踢"的规则只看 sid 级，不能被 sub 级（踢全部）触发
        var lookups = new List<(string? Sid, string? Sub)>();
        var service = NewService(new FakeReader((sid, sub) =>
        {
            lookups.Add((sid, sub));
            return null;
        }));

        await service.IsActiveAsync(Context(AccessTokenValidation, sub: "user-1", sid: "sid-1"));

        Assert.Equal(2, lookups.Count);
        Assert.Contains(("sid-1", (string?)null), lookups);
        Assert.Contains(((string?)null, "user-1"), lookups);
    }

    [Fact]
    public async Task Subject_level_watermark_hits_tokens_of_any_session_including_tokens_without_a_sid()
    {
        // 踢全部只写 sub 级水位线：不管令牌带不带 sid、属于哪个浏览器会话，早于它登录的令牌都失效
        var service = NewService(new FakeReader((_, sub) => sub == "user-1" ? 2_000_000L : null));

        var withSid = Context(AccessTokenValidation, sid: "browser-b", authTime: 1_000);
        var withoutSid = Context(AccessTokenValidation, sid: null, authTime: 1_000);
        var otherUser = Context(AccessTokenValidation, sub: "user-2", sid: "browser-b", authTime: 1_000);
        var sameSecond = Context(AccessTokenValidation, sid: "browser-b", authTime: 2_000);
        foreach (var context in new[] { withSid, withoutSid, otherUser, sameSecond })
        {
            await service.IsActiveAsync(context);
        }

        Assert.False(withSid.IsActive);
        Assert.False(withoutSid.IsActive);
        Assert.True(otherUser.IsActive);
        Assert.True(sameSecond.IsActive); // 与踢人同一秒重新登录：不误伤
    }

    [Fact]
    public async Task App_session_is_inactive_after_its_own_sid_marker_but_a_later_login_survives_the_subject_watermark()
    {
        // sid 级标记：该 App 登录被单独踢过，有标记即被踢（不比较时间，同一秒内签发的令牌也拦得住）
        var single = NewService(new FakeReader((sid, _) => sid == "app:one" ? 2_000_999L : null));
        var kicked = Context(AccessTokenValidation, sid: "app:one", authTime: 9_999);
        var neighbour = Context(AccessTokenValidation, sid: "app:two", authTime: 1_000);
        await single.IsActiveAsync(kicked);
        await single.IsActiveAsync(neighbour);
        Assert.False(kicked.IsActive);
        Assert.True(neighbour.IsActive);

        // sub 级水位线（踢全部）：只按时间比较，不触发 App 规则，踢全部之后新登录的 App 会话不能被拦下
        var all = NewService(new FakeReader((_, sub) => sub == "user-1" ? 2_000_000L : null));
        var earlier = Context(AccessTokenValidation, sid: "app:old", authTime: 1_999);
        var later = Context(AccessTokenValidation, sid: "app:new", authTime: 2_001);
        await all.IsActiveAsync(earlier);
        await all.IsActiveAsync(later);
        Assert.False(earlier.IsActive);
        Assert.True(later.IsActive);
    }

    [Fact]
    public async Task Session_level_watermark_only_hits_the_matching_sid()
    {
        // 模拟 Redis 里只有 sid-A 的水位线（踢整个浏览器）
        var service = NewService(new FakeReader((sid, _) => sid == "sid-A" ? 2_000_000L : null));

        var sameSession = Context(AccessTokenValidation, sid: "sid-A", authTime: 1_000);
        var otherSession = Context(AccessTokenValidation, sid: "sid-B", authTime: 1_000);
        var noSid = Context(AccessTokenValidation, sid: null, authTime: 1_000);
        await service.IsActiveAsync(sameSession);
        await service.IsActiveAsync(otherSession);
        await service.IsActiveAsync(noSid);

        Assert.False(sameSession.IsActive);
        Assert.True(otherSession.IsActive);
        // 回填 sid 之前签发的令牌没有 sid：sid 级水位线匹配不上，只能靠 sub 级（踢全部）
        Assert.True(noSid.IsActive);
    }

    [Fact]
    public async Task Token_without_auth_time_is_active_even_when_a_watermark_exists()
    {
        // 缺 auth_time 无法判定签发时刻，必须放行：IS4 签发的令牌正常都带 auth_time（含 token-exchange 的模拟令牌），缺失只会来自非常规令牌
        var service = NewService(new FakeReader((_, _) => long.MaxValue));
        var context = Context(AccessTokenValidation, authTime: null);

        await service.IsActiveAsync(context);

        Assert.True(context.IsActive);
    }

    [Fact]
    public async Task Token_without_sub_is_active()
    {
        var called = false;
        var service = NewService(new FakeReader((_, _) =>
        {
            called = true;
            return long.MaxValue;
        }));
        var context = Context(AccessTokenValidation, sub: null);

        await service.IsActiveAsync(context);

        Assert.True(context.IsActive);
        Assert.False(called);
    }

    [Fact]
    public async Task Watermark_store_failure_is_fail_open()
    {
        var service = NewService(new FakeReader((_, _) => throw new InvalidOperationException("redis down")));
        var context = Context(AccessTokenValidation);

        await service.IsActiveAsync(context);

        Assert.True(context.IsActive);
    }

    [Fact]
    public async Task Authorize_client_revocation_store_failure_is_fail_open()
    {
        // authorize 的单客户端撤销读 Redis 失败时不能把授权流程打成 500：按未撤销处理（结果与"该客户端没被踢"一致）
        var reader = new ThrowingReader();
        var generator = new ClientSessionInteraction(null!, NullLogger<AuthorizeInteractionResponseGenerator>.Instance,
            new NoConsent(), NewService(reader), reader);
        var request = new ValidatedAuthorizeRequest
        {
            Client = new Client { ClientId = "a" }, SessionId = "browser",
            Subject = new IdentityServerUser("user-1") { IdentityProvider = "local" }.CreatePrincipal(),
            PromptModes = new List<string> { "none" },
            ValidatedResources = new ResourceValidationResult(new Resources())
        };

        var result = await generator.ProcessInteractionAsync(request);

        Assert.Null(result.Error);
        Assert.False(result.IsLogin);
    }

    [Fact]
    public async Task Cookie_watermark_store_failure_is_fail_open_and_keeps_the_principal()
    {
        // 门户 Cookie 校验读不到水位线（Redis 宕机）时不拒绝、不抛：否则全体门户用户会在每个请求上 500 / 被集体登出
        var mux = DispatchProxy.Create<IConnectionMultiplexer, ThrowingMuxProxy>();
        var services = new ServiceCollection().AddSingleton(mux).BuildServiceProvider();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "user-1") }, "test"));
        var properties = new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            Items = { ["session_id"] = "sid-1" }
        };
        var ticket = new AuthenticationTicket(principal, properties, IdentityServerConstants.DefaultCookieAuthenticationScheme);
        var context = new CookieValidatePrincipalContext(
            new DefaultHttpContext { RequestServices = services },
            new AuthenticationScheme(IdentityServerConstants.DefaultCookieAuthenticationScheme, null, typeof(CookieAuthenticationHandler)),
            new CookieAuthenticationOptions(),
            ticket);

        await SsoKickWatermark.RejectKickedSessionAsync(context);

        Assert.Same(principal, context.Principal);
    }

    /// <summary>Redis 客户端一调用就失败（模拟 Redis 宕机 / 超时）。</summary>
    class ThrowingMuxProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException("redis down");
    }

    sealed class ThrowingReader : IKickWatermarkReader
    {
        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub) => throw new InvalidOperationException("redis down");

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => throw new InvalidOperationException("redis down");
    }

    // ---------------------------------------------------------------- ClientUserSession：被拒 Cookie 不能抛异常

    [Fact]
    public async Task Client_list_without_a_session_is_empty_and_never_touches_the_cache()
    {
        // 被水位线拒绝的 Cookie：没有 principal，sessionId 为 null，旧实现拿 null 当缓存键抛异常
        var session = new RejectedCookieSession(NoCallCache());

        Assert.Empty(await session.GetClientListAsync());
    }

    [Fact]
    public async Task Logout_notification_context_without_a_session_is_null()
    {
        // 真实失败路径：IS4 的 IdentityServerMiddleware 在响应开始（OnStarting）时，只要登出标志被置位，
        // 就调用 GetLogoutNotificationContext() → GetClientListAsync()；这里抛异常会让 /connect/endsession 直接 500
        var session = new RejectedCookieSession(NoCallCache());

        Assert.Null(await session.GetLogoutNotificationContext());
    }

    [Fact]
    public async Task Adding_a_client_without_a_session_neither_throws_nor_touches_the_cache()
    {
        var session = new RejectedCookieSession(NoCallCache());

        await session.AddClientIdAsync("MASA_STACK");
    }

    [Fact]
    public async Task Removing_the_session_cookie_without_a_session_neither_throws_nor_touches_the_cache()
    {
        var session = new RejectedCookieSession(NoCallCache());

        await session.RemoveSessionIdCookieAsync();
    }

    // ---------------------------------------------------------------- 工具

    static string AccessTokenValidation => IdentityServerConstants.ProfileIsActiveCallers.AccessTokenValidation;

    [Theory]
    [InlineData("browser", "a", "none", "login_required", false)]
    [InlineData("browser", "a", null, null, true)]
    [InlineData("browser", "b", "none", null, false)]
    [InlineData("new-sid", "a", "none", null, false)]
    public async Task Authorize_requires_fresh_login_only_for_revoked_browser_client(string sid, string client, string? prompt, string? error, bool login)
    {
        var reader = new FakeReader((_, _) => null);
        var generator = new ClientSessionInteraction(null!, NullLogger<AuthorizeInteractionResponseGenerator>.Instance,
            new NoConsent(), NewService(reader), reader);
        var request = new ValidatedAuthorizeRequest
        {
            Client = new Client { ClientId = client }, SessionId = sid,
            Subject = new IdentityServerUser("user-1") { IdentityProvider = "local" }.CreatePrincipal(),
            PromptModes = prompt == null ? new List<string>() : new List<string> { prompt },
            ValidatedResources = new ResourceValidationResult(new Resources())
        };
        var result = await generator.ProcessInteractionAsync(request);
        Assert.Equal(error, result.Error);
        Assert.Equal(login, result.IsLogin);
    }

    sealed class NoConsent : IConsentService
    {
        public Task<bool> RequiresConsentAsync(ClaimsPrincipal subject, Client client, IEnumerable<ParsedScopeValue> scopes) => Task.FromResult(false);
        public Task UpdateConsentAsync(ClaimsPrincipal subject, Client client, IEnumerable<ParsedScopeValue> scopes) => throw new NotSupportedException();
    }

    static UserProfileService NewService(IKickWatermarkReader reader)
        // IsActiveAsync 对人类主体不用 IAuthClient / HttpContext；IConnectionMultiplexer 仅在令牌带 agent_id 时才读
        => new(null!, new HttpContextAccessor(), reader, NullLogger<UserProfileService>.Instance,
            DispatchProxy.Create<IConnectionMultiplexer, NoopMuxProxy>(), new StubMcpResourceCatalog());

    class NoopMuxProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            if (targetMethod.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var t = targetMethod.ReturnType.GetGenericArguments()[0];
                var val = t.IsValueType || t.IsInterface ? Activator.CreateInstance(t) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, new[] { val });
            }
            if (targetMethod.ReturnType.IsInterface)
                return DispatchProxy.Create(targetMethod.ReturnType, typeof(NoopMuxProxy));
            return null;
        }
    }

    static IsActiveContext Context(string caller, string? sub = "user-1", string? sid = null, long? authTime = 1_000)
    {
        var claims = new List<Claim>();
        if (sub != null)
        {
            claims.Add(new Claim("sub", sub));
        }

        if (sid != null)
        {
            claims.Add(new Claim("sid", sid));
        }

        if (authTime != null)
        {
            claims.Add(new Claim("auth_time", authTime.Value.ToString(), ClaimValueTypes.Integer64));
        }

        return new IsActiveContext(
            new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            new Client { ClientId = "MASA_STACK" },
            caller);
    }

    static IDistributedCacheClient NoCallCache() => DispatchProxy.Create<IDistributedCacheClient, NoCallCacheProxy>();

    sealed class FakeReader : IKickWatermarkReader
    {
        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => Task.FromResult((sub, sid, clientId) == ("user-1", "browser", "a"));
        readonly Func<string?, string?, long?> _lookup;

        public FakeReader(Func<string?, string?, long?> lookup) => _lookup = lookup;

        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub) => Task.FromResult(_lookup(sid, sub));
    }

    /// <summary>缓存一调用就失败：这些场景里没有会话，不应该有任何缓存访问。</summary>
    class NoCallCacheProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"the cache must not be touched without a session: {targetMethod?.Name}");
    }

    /// <summary>
    /// 模拟"Cookie 被水位线拒绝"之后的会话：认证没有产出 principal / properties，
    /// 于是 <c>GetSessionIdAsync()</c> 为 null（与生产里被 RejectPrincipal 的请求一致）。
    /// </summary>
    sealed class RejectedCookieSession : ClientUserSession
    {
#pragma warning disable CS0618 // ISystemClock 在新版 ASP.NET Core 中标记过时，IS4 4.1.2 的构造函数仍要求它
        public RejectedCookieSession(IDistributedCacheClient cache)
            : base(
                new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
                null!,
                new IdentityServerOptions(),
                new Microsoft.AspNetCore.Authentication.SystemClock(),
                NullLogger<IUserSession>.Instance,
                cache)
        {
        }
#pragma warning restore CS0618

        protected override Task AuthenticateAsync() => Task.CompletedTask;
    }
}
