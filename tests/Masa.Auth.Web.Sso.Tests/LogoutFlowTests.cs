// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using System.Security.Claims;
using IdentityServer4.Services;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Controllers;
using Masa.Auth.Web.Sso.Global;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 登出入口（<see cref="AccountController.Logout(string, string?)"/>）：
/// - 带登录态的 GET 直接登出，签出之前先终止整个浏览器会话（水位线 + 删 grant），终止失败不阻断登出；
/// - 跨站导航（Sec-Fetch-Site: cross-site，模型绑定进 <c>secFetchSite</c> 参数）一律不登出——任何站点都能让用户的浏览器 GET 这个地址（ASVS 10.6.2），
///   第三方站点放链接 / 图片 / iframe 不能强制登出用户；
/// - 头缺失（2019 年前的老浏览器）、none / same-origin / same-site 照常登出。
/// 直接调用控制器方法：控制器依赖的服务全部用桩替换，所有副作用按发生顺序记进同一份日志，用来断言"签出之前"。
/// </summary>
public class LogoutFlowTests
{
    const string Sub = "sub-1";
    const string Sid = "sid-1";

    #region GET：登出与跨站拒绝

    [Fact]
    public async Task Get_signs_out_and_terminates_the_browser_session()
    {
        var rig = new Rig { SecFetchSite = "same-origin" };
        var controller = rig.Build();

        var result = await controller.Logout("own-id", rig.SecFetchSite);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/Account/Logout/Loggedout?logoutId=own-id", redirect.Url);
        // 终止会话必须在签出之前：签出后就取不到 sid 了；已有的 logoutId 直接沿用，不再新建
        Assert.Equal(
            new[] { $"terminate:{Sub}:{Sid}", "sign-out", "event:UserLogoutSuccessEvent" },
            rig.Log);
    }

    [Fact]
    public async Task Get_without_a_logout_id_creates_the_context_before_the_sign_out()
    {
        var rig = new Rig { CreatedLogoutId = "created-id" };
        var controller = rig.Build();

        var result = await controller.Logout(secFetchSite: rig.SecFetchSite);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/Account/Logout/Loggedout?logoutId=created-id", redirect.Url);
        // 登出上下文要从当前会话读取客户端列表，必须先于签出
        Assert.Equal(
            new[] { "create-logout-context", $"terminate:{Sub}:{Sid}", "sign-out", "event:UserLogoutSuccessEvent" },
            rig.Log);
    }

    [Theory]
    [InlineData(null)]          // 2019 年前的老浏览器不带 Fetch Metadata 头：退化为旧行为，照常登出
    [InlineData("none")]        // 地址栏 / 书签
    [InlineData("same-origin")] // 本站页面发起的导航（菜单、首页按钮、endsession 经 /account/logout 页的跳转）
    [InlineData("same-site")]   // 同站：SSO 与门户常在同一个注册域的不同子域
    public async Task Get_without_cross_site_metadata_signs_out(string? fetchSite)
    {
        var rig = new Rig { SecFetchSite = fetchSite };
        var controller = rig.Build();

        var result = await controller.Logout("own-id", rig.SecFetchSite);

        Assert.IsType<RedirectResult>(result);
        Assert.Contains("sign-out", rig.Log);
        Assert.Contains("event:UserLogoutSuccessEvent", rig.Log);
    }

    [Fact]
    public async Task Get_from_a_cross_site_navigation_is_rejected_without_signing_out()
    {
        // 第三方站点用链接 / 图片 / iframe 让用户浏览器访问 /logout：不登出
        var rig = new Rig { SecFetchSite = "cross-site" };
        var controller = rig.Build();

        var result = await controller.Logout("own-id", rig.SecFetchSite);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/", redirect.Url);
        // 什么都没发生：没有终止会话、没有签出、没有登出事件，也没有创建登出上下文
        Assert.Empty(rig.Log);
    }

    [Fact]
    public async Task Get_without_a_login_redirects_to_the_logged_out_page_without_signing_out()
    {
        // 匿名检查先于跨站检查：没有登录态就没有会话可终止，无论来源一律回"已登出"页
        var rig = new Rig { Authenticated = false, SecFetchSite = "cross-site" };
        var controller = rig.Build();

        var result = await controller.Logout("whatever", rig.SecFetchSite);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/Account/Logout/Loggedout?logoutId=whatever", redirect.Url);
        Assert.Empty(rig.Log);
    }

    #endregion

    #region 会话终止与副作用

    [Fact]
    public async Task A_failing_session_termination_does_not_block_the_logout()
    {
        var rig = new Rig { TerminatorFailure = new InvalidOperationException("redis is down") };
        var controller = rig.Build();

        var result = await controller.Logout();

        Assert.IsType<RedirectResult>(result);
        Assert.Contains("sign-out", rig.Log);
        Assert.Contains("event:UserLogoutSuccessEvent", rig.Log);
    }

    [Fact]
    public async Task Logout_without_a_session_id_skips_the_termination_but_still_signs_out()
    {
        var rig = new Rig { SessionId = null };
        var controller = rig.Build();

        await controller.Logout();

        Assert.DoesNotContain(rig.Log, entry => entry.StartsWith("terminate"));
        Assert.Contains("sign-out", rig.Log);
    }

    [Fact]
    public async Task Logout_deletes_the_browser_cookies_but_keeps_the_language_cookie()
    {
        var rig = new Rig { RequestCookies = $"{CookieKeyConfig.LangCookieKey}=zh-CN; other=1" };
        var controller = rig.Build();

        await controller.Logout();

        var setCookies = rig.Http.Response.Headers.SetCookie.ToString();
        Assert.Contains("other=;", setCookies);
        Assert.DoesNotContain(CookieKeyConfig.LangCookieKey, setCookies);
    }

    #endregion

    #region 水位线写入

    [Fact]
    public async Task The_session_watermark_is_written_under_the_sid_key_with_the_watermark_ttl()
    {
        var writes = new List<(string Key, string Value, TimeSpan? Expiry)>();
        var database = Stub.Create<IDatabase>((method, args) =>
        {
            Assert.Equal("StringSetAsync", method.Name);
            writes.Add((args![0]!.ToString()!, args[1]!.ToString()!, (TimeSpan?)args[2]));
            return Task.FromResult(true);
        });
        var mux = Stub.Create<IConnectionMultiplexer>((method, _) =>
            method.Name == "GetDatabase" ? database : throw new InvalidOperationException(method.Name));

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await new RedisKickWatermarkWriter(mux).MarkSessionKickedAsync("sid-9");

        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var write = Assert.Single(writes);
        Assert.Equal(OnlineUserConsts.KickedAtSessionKey("sid-9"), write.Key);
        var writtenAt = long.Parse(write.Value);
        Assert.InRange(writtenAt, before, after);
        // TTL 取 Cookie 的最长寿命（OnlineUserConsts.SsoCookieMaxLifetime）：用户自己登出，只需覆盖这个浏览器会话的 Cookie，
        // 不读库追踪客户端的刷新令牌寿命（Admin 的安全类踢人才按库取较大者）
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, write.Expiry);
    }

    [Fact]
    public async Task The_session_watermark_ttl_is_the_shared_cookie_constant()
    {
        // 登出写的水位线 TTL 与门户 Cookie、门户行取同一个常量：Admin 踢人算 TTL 下限时用的也是它
        TimeSpan? expiry = null;
        var database = Stub.Create<IDatabase>((method, args) =>
        {
            expiry = (TimeSpan?)args![2];
            return Task.FromResult(true);
        });
        var mux = Stub.Create<IConnectionMultiplexer>((method, _) =>
            method.Name == "GetDatabase" ? database : throw new InvalidOperationException(method.Name));

        await new RedisKickWatermarkWriter(mux).MarkSessionKickedAsync("sid-9");

        Assert.Equal(TimeSpan.FromDays(30), expiry);
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, expiry);
    }

    #endregion

    #region 测试装置

    sealed class Rig
    {
        /// <summary>所有副作用按发生顺序记在这里，用来断言"终止会话先于签出"这类顺序。</summary>
        public List<string> Log { get; } = new();

        public bool Authenticated { get; init; } = true;
        public string? SessionId { get; init; } = Sid;
        public string? CreatedLogoutId { get; init; } = "created-id";
        public Exception? TerminatorFailure { get; init; }
        public string? RequestCookies { get; init; }

        /// <summary>null 表示请求不带 Sec-Fetch-Site 头（老浏览器）。</summary>
        public string? SecFetchSite { get; init; }
        public DefaultHttpContext Http { get; } = new();

        public AccountController Build()
        {
            // GET 登出不读取登出消息（logoutId 只透传给重定向），桩上只保留 CreateLogoutContextAsync：
            // 控制器一旦回头去调 GetLogoutContextAsync，所有测试都会在这里抛出来
            var interaction = Stub.Create<IIdentityServerInteractionService>((method, _) =>
            {
                Assert.Equal(nameof(IIdentityServerInteractionService.CreateLogoutContextAsync), method.Name);
                Log.Add("create-logout-context");
                return Task.FromResult(CreatedLogoutId);
            });

            var session = Stub.Create<IUserSession>((method, _) => method.Name == nameof(IUserSession.GetSessionIdAsync)
                ? Task.FromResult(SessionId)
                : throw new InvalidOperationException($"unexpected call on the user session: {method.Name}"));

            var events = Stub.Create<IEventService>((method, args) =>
            {
                Assert.Equal(nameof(IEventService.RaiseAsync), method.Name);
                Log.Add($"event:{args![0]!.GetType().Name}");
                return Task.CompletedTask;
            });

            var authentication = Stub.Create<IAuthenticationService>((method, _) =>
            {
                Assert.Equal(nameof(IAuthenticationService.SignOutAsync), method.Name);
                Log.Add("sign-out");
                return Task.CompletedTask;
            });

            var terminator = new RecordingTerminator(Log, TerminatorFailure);

            var services = new ServiceCollection().AddSingleton(authentication).BuildServiceProvider();
            Http.RequestServices = services;
            Http.User = Authenticated
                ? new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", Sub) }, "test"))
                : new ClaimsPrincipal(new ClaimsIdentity());
            if (RequestCookies != null)
            {
                Http.Request.Headers.Cookie = RequestCookies;
            }

            return new AccountController(
                interaction,
                events,
                authClient: null!,
                new Masa.Blazor.I18n(new Masa.Blazor.MasaBlazorOptions()),
                session,
                terminator,
                NullLogger<AccountController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = Http }
            };
        }
    }

    sealed class RecordingTerminator : ILogoutSessionTerminator
    {
        readonly List<string> _log;
        readonly Exception? _failure;

        public RecordingTerminator(List<string> log, Exception? failure)
        {
            _log = log;
            _failure = failure;
        }

        public Task TerminateAsync(string subjectId, string sessionId)
        {
            _log.Add($"terminate:{subjectId}:{sessionId}");
            return _failure == null ? Task.CompletedTask : Task.FromException(_failure);
        }
    }

    /// <summary>通用接口桩：每次调用交给 <see cref="Handler"/>，返回值原样交回（DispatchProxy 要求公开的非密封类）。</summary>
    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (method, _) =>
            throw new InvalidOperationException($"unexpected call: {method.Name}");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);

        public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, Stub>();
            ((Stub)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    #endregion
}
