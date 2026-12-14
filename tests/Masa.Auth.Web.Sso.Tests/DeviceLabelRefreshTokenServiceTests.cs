// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using System.Security.Claims;
using IdentityServer4.Models;
using IdentityServer4.Services;
using IdentityServer4.Stores;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using IsClient = IdentityServer4.Models.Client;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// App（token-only 登录，sid 形如 <c>app:...</c>）的 refresh_token 行没有门户行可借，设备标签与登录 IP 在签发 refresh_token 时
/// 写进它自己的 Description（<see cref="DeviceLabelRefreshTokenService"/>）。只在登录那一刻写；轮换续期沿用同一份，不更新。
/// </summary>
public class DeviceLabelRefreshTokenServiceTests
{
    const string AppSid = "app:2f1c";

    [Fact]
    public async Task App_login_records_the_device_label_and_the_source_ip()
    {
        var (service, store) = NewService(Request("okhttp/4.12", "203.0.113.7"));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(AppSid), Client());

        Assert.Equal("masa-device:OkHttp|203.0.113.7", Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task App_login_without_a_recognizable_agent_still_records_the_ip()
    {
        var (service, store) = NewService(Request("unrecognized client", "2001:db8::1"));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(AppSid), Client());

        Assert.Equal("masa-device:|2001:db8::1", Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task App_login_normalizes_an_ipv4_mapped_address()
    {
        var (service, store) = NewService(Request("okhttp/4.12", "::ffff:198.51.100.4"));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(AppSid), Client());

        Assert.Equal("masa-device:OkHttp|198.51.100.4", Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task App_login_without_a_remote_address_keeps_the_label_only_format()
    {
        var (service, store) = NewService(Request("okhttp/4.12", ip: null));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(AppSid), Client());

        Assert.Equal("masa-device:OkHttp", Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task Browser_session_tokens_are_left_alone_because_their_device_lives_on_the_portal_row()
    {
        // Web 客户端的 refresh_token 行（sid 是浏览器会话）不写 Description：设备与 IP 取同 sid 的门户行
        var (service, store) = NewService(Request("okhttp/4.12", "203.0.113.7"));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken("browser-sid"), Client());

        Assert.Null(Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task Token_without_a_session_id_is_left_alone()
    {
        var (service, store) = NewService(Request("okhttp/4.12", "203.0.113.7"));

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(sid: null), Client());

        Assert.Null(Assert.Single(store.Stored).AccessToken.Description);
    }

    [Fact]
    public async Task App_login_without_an_http_context_stores_no_description()
    {
        var (service, store) = NewService(http: null);

        await service.CreateRefreshTokenAsync(Subject(), AccessToken(AppSid), Client());

        Assert.Null(Assert.Single(store.Stored).AccessToken.Description);
    }

    static (DeviceLabelRefreshTokenService Service, RecordingRefreshTokenStore Store) NewService(HttpContext? http)
    {
        var store = new RecordingRefreshTokenStore();
#pragma warning disable CS0618 // DefaultRefreshTokenService 的构造函数就是以 ISystemClock 为参数
        var clock = new Microsoft.AspNetCore.Authentication.SystemClock();
#pragma warning restore CS0618
        var service = new DeviceLabelRefreshTokenService(
            store, new NoProfileService(), clock, NullLogger<DefaultRefreshTokenService>.Instance,
            new HttpContextAccessor { HttpContext = http });
        return (service, store);
    }

    static HttpContext Request(string agent, string? ip)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.UserAgent = agent;
        http.Connection.RemoteIpAddress = ip is null ? null : IPAddress.Parse(ip);
        return http;
    }

    static ClaimsPrincipal Subject() => new(new ClaimsIdentity(new[] { new Claim("sub", "sub-1") }, "test"));

    static Token AccessToken(string? sid)
    {
        var token = new Token("access_token") { ClientId = "mobile" };
        if (sid != null)
        {
            token.Claims.Add(new Claim("sid", sid));
        }
        return token;
    }

    static IsClient Client() => new() { ClientId = "mobile", RefreshTokenExpiration = TokenExpiration.Sliding, SlidingRefreshTokenLifetime = 3600 };

    sealed class RecordingRefreshTokenStore : IRefreshTokenStore
    {
        public List<RefreshToken> Stored { get; } = new();

        public Task<string> StoreRefreshTokenAsync(RefreshToken refreshToken)
        {
            Stored.Add(refreshToken);
            return Task.FromResult("handle");
        }

        public Task UpdateRefreshTokenAsync(string handle, RefreshToken refreshToken) => throw new NotSupportedException();

        public Task<RefreshToken> GetRefreshTokenAsync(string refreshTokenHandle) => throw new NotSupportedException();

        public Task RemoveRefreshTokenAsync(string refreshTokenHandle) => throw new NotSupportedException();

        public Task RemoveRefreshTokensAsync(string subjectId, string clientId) => throw new NotSupportedException();
    }

    sealed class NoProfileService : IProfileService
    {
        public Task GetProfileDataAsync(ProfileDataRequestContext context) => throw new NotSupportedException();

        public Task IsActiveAsync(IsActiveContext context) => throw new NotSupportedException();
    }
}
