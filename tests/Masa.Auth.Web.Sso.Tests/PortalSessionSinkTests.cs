// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Events;
using IdentityServer4.Models;
using IdentityServer4.Services;
using IdentityServer4.Stores;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Events;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Xunit;
using IsGrant = IdentityServer4.Models.PersistedGrant;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 门户会话行的落库（<see cref="IdentityServerEventSink"/>）。
/// 门户行不对应任何真实客户端，但 PersistedGrant.ClientId 列非空：这里填的是行类型本身（sso_session），
/// 不是另造的客户端名；识别门户行靠 Type，没有任何逻辑读 ClientId 这一列。
/// </summary>
public class PortalSessionSinkTests
{
    [Fact]
    public async Task Login_success_stores_a_portal_row_keyed_by_subject_and_session()
    {
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        var row = Assert.Single(store.Stored);
        Assert.Equal(OnlineUserConsts.PortalSessionType, row.Type);
        Assert.Equal($"{OnlineUserConsts.PortalSessionKeyPrefix}sub-1:sid-1", row.Key);
        Assert.Equal("sub-1", row.SubjectId);
        Assert.Equal("sid-1", row.SessionId);
    }

    [Fact]
    public async Task Portal_row_client_id_is_the_row_type_not_an_invented_client_name()
    {
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        var row = Assert.Single(store.Stored);
        Assert.False(string.IsNullOrEmpty(row.ClientId)); // 列非空
        Assert.Equal(OnlineUserConsts.PortalSessionType, row.ClientId);
    }

    [Fact]
    public async Task Login_without_a_browser_session_stores_no_portal_row()
    {
        // ROPC 等 token-only 登录没有 sid：它们的会话由 refresh_token 行承载
        var store = new RecordingGrantStore();
        var sink = NewSink(store, sessionId: null);

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Empty(store.Stored);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36 Edg/131.0", "masa-device:Edge · Windows")]
    [InlineData("unrecognized client", null)]
    [InlineData("okhttp/4.12", "masa-device:OkHttp")]
    [InlineData("Mobile/1 (Linux; Android 14; Pixel 8 Build/AP2A)", "masa-device:Pixel 8 · Android")]
    [InlineData("", null)]
    public async Task Login_records_only_recognized_device_information(string agent, string? expected)
    {
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = agent;
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });
        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));
        Assert.Equal(expected, Assert.Single(store.Stored).Description);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36", "203.0.113.7", "masa-device:Chrome · Windows|203.0.113.7")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36", "2001:db8::1", "masa-device:Chrome · Windows|2001:db8::1")]
    [InlineData("unrecognized client", "203.0.113.7", "masa-device:|203.0.113.7")] // 没有可识别的标签，IP 仍然记录
    [InlineData("", "2001:db8::1", "masa-device:|2001:db8::1")]
    [InlineData("okhttp/4.12", "::ffff:10.0.0.1", "masa-device:OkHttp|10.0.0.1")] // 双栈监听时 IPv4 客户端以映射地址出现：还原成 IPv4
    [InlineData("okhttp/4.12", "fe80::1%12", "masa-device:OkHttp|fe80::1")] // scope id 只对本机有意义：丢弃
    public async Task Login_records_the_source_ip_next_to_the_device_label(string agent, string ip, string expected)
    {
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = agent;
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Equal(expected, Assert.Single(store.Stored).Description);
    }

    [Fact]
    public async Task Login_without_a_remote_address_keeps_the_label_only_format()
    {
        // 没有来源地址（如 Unix socket、测试宿主）：输出与加 IP 之前逐字相同
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36";
        http.Connection.RemoteIpAddress = null;
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Equal("masa-device:Chrome · Windows", Assert.Single(store.Stored).Description);
    }

    [Fact]
    public async Task Login_without_an_http_context_stores_no_description()
    {
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid");

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Null(Assert.Single(store.Stored).Description);
    }

    [Fact]
    public async Task The_longest_description_still_fits_the_existing_description_column()
    {
        // auth.PersistedGrant.Description 是 nvarchar(200)，本功能不改表结构：
        // 最长的标签（48 个字符的机型 + 浏览器 + 系统）加上最长的 IPv6 文本也要放得下
        var model = new string('M', 48);
        var ip = "1111:2222:3333:4444:5555:6666:7777:8888";
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = $"Mozilla/5.0 (Linux; Android 14; {model} Build/AP2A) AppleWebKit/537.36 Chrome/131.0 Mobile Safari/537.36";
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        var description = Assert.Single(store.Stored).Description!;
        Assert.Equal($"masa-device:{model} · Chrome · Android|{ip}", description);
        Assert.True(description.Length < 200, $"description is {description.Length} characters long");
    }

    [Fact]
    public async Task Forwarded_client_address_is_what_gets_recorded_once_the_pipeline_has_restored_it()
    {
        // 端到端的一半：转发头中间件把代理地址换成真实客户端地址之后，落库的是客户端地址而不是代理地址
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = "okhttp/4.12";
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.5"); // 网关
        http.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        var options = Masa.Auth.Web.Sso.Infrastructure.ClientIpForwarding.CreateOptions(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var forwarding = new Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware(
            _ => Task.CompletedTask, NullLoggerFactory.Instance, Microsoft.Extensions.Options.Options.Create(options));
        await forwarding.Invoke(http);
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Equal("masa-device:OkHttp|203.0.113.7", Assert.Single(store.Stored).Description);
    }

    [Fact]
    public async Task Portal_row_expires_after_the_default_thirty_days_without_configuration()
    {
        // 与此前写死的 30 天一致（常量 OnlineUserConsts.SsoCookieMaxLifetime）
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        var before = DateTime.UtcNow;
        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));
        var after = DateTime.UtcNow;

        var row = Assert.Single(store.Stored);
        Assert.InRange(row.Expiration!.Value, before.AddDays(30), after.AddDays(30));
    }

    [Fact]
    public async Task Portal_row_expiration_is_the_shared_cookie_constant()
    {
        // 门户行代表浏览器会话：寿命就是门户 Cookie 的最长寿命，两处取同一个常量，不会漂移
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        var before = DateTime.UtcNow;
        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));
        var after = DateTime.UtcNow;

        var row = Assert.Single(store.Stored);
        var lifetime = OnlineUserConsts.PortalSessionLifetime;
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, lifetime);
        Assert.InRange(row.Expiration!.Value, before.Add(lifetime), after.Add(lifetime));
    }

    static IdentityServerEventSink NewSink(
        IPersistedGrantStore store, string? sessionId, Microsoft.AspNetCore.Http.IHttpContextAccessor? http = null)
    {
        var session = DispatchProxy.Create<IUserSession, SessionProxy>();
        ((SessionProxy)(object)session).SessionId = sessionId;
        return new IdentityServerEventSink(
            NullLogger<IdentityServerEventSink>.Instance, session, store, http);
    }

    /// <summary>只实现事件接收器会用到的 <c>GetSessionIdAsync</c>，其余成员一调用就失败。</summary>
    class SessionProxy : DispatchProxy
    {
        public string? SessionId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IUserSession.GetSessionIdAsync)
                ? Task.FromResult(SessionId)
                : throw new InvalidOperationException($"unexpected call on the user session: {targetMethod?.Name}");
    }

    sealed class RecordingGrantStore : IPersistedGrantStore
    {
        public List<IsGrant> Stored { get; } = new();

        public Task StoreAsync(IsGrant grant)
        {
            Stored.Add(grant);
            return Task.CompletedTask;
        }

        public Task<IsGrant> GetAsync(string key) => throw new NotSupportedException();

        public Task<IEnumerable<IsGrant>> GetAllAsync(PersistedGrantFilter filter) => throw new NotSupportedException();

        public Task RemoveAsync(string key) => throw new NotSupportedException();

        public Task RemoveAllAsync(PersistedGrantFilter filter) => throw new NotSupportedException();
    }
}
