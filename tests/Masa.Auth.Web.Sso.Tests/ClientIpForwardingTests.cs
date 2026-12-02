// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using Masa.Auth.Web.Sso.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 登录 IP 的来源（<see cref="ClientIpForwarding"/>）：SSO 在网关之后时，把可信代理发来的 X-Forwarded-For 还原成
/// <c>Connection.RemoteIpAddress</c>。两部分：配置怎么变成选项（默认值、覆盖、非法值启动失败），以及选项交给真实的
/// <see cref="ForwardedHeadersMiddleware"/> 之后的行为（可信代理被采信、不可信代理被忽略、客户端自带的头不能冒充、不碰 scheme / host）。
/// </summary>
public class ClientIpForwardingTests
{
    const string ProxiesKey = ClientIpForwarding.KnownProxiesKey;
    const string NetworksKey = ClientIpForwarding.KnownNetworksKey;
    const string LimitKey = ClientIpForwarding.ForwardLimitKey;

    #region 配置 → 选项

    [Fact]
    public void Defaults_forward_only_the_client_address_and_trust_loopback_and_private_networks()
    {
        var options = ClientIpForwarding.CreateOptions(Config());

        Assert.Equal(ForwardedHeaders.XForwardedFor, options.ForwardedHeaders); // 不碰 scheme / host：它们决定 IS4 的 issuer 与跳转地址
        Assert.Equal(1, options.ForwardLimit);
        Assert.Empty(options.KnownProxies);
        Assert.Equal(ClientIpForwarding.DefaultTrustedNetworks.Count, options.KnownIPNetworks.Count);
        foreach (var trusted in new[] { "127.0.0.1", "::1", "10.2.3.4", "172.16.0.1", "172.31.255.254", "192.168.1.1", "fd00::1" })
        {
            Assert.True(Trusts(options, trusted), trusted);
        }

        foreach (var untrusted in new[] { "203.0.113.7", "172.32.0.1", "11.0.0.1", "2001:db8::1" })
        {
            Assert.False(Trusts(options, untrusted), untrusted);
        }
    }

    [Fact]
    public void Configured_proxies_replace_the_defaults()
    {
        // 配了任意一个列表，默认的回环 + 私网就不再生效：生产环境应收窄成网关的真实地址
        var options = ClientIpForwarding.CreateOptions(Config((ProxiesKey, "10.1.2.3, 10.1.2.4;10.1.2.5")));

        Assert.Equal(3, options.KnownProxies.Count);
        Assert.Empty(options.KnownIPNetworks);
        Assert.True(Trusts(options, "10.1.2.4"));
        Assert.False(Trusts(options, "10.9.9.9"));
        Assert.False(Trusts(options, "127.0.0.1"));
    }

    [Fact]
    public void Configured_networks_replace_the_defaults()
    {
        var options = ClientIpForwarding.CreateOptions(Config((NetworksKey, "100.64.0.0/10")));

        Assert.Empty(options.KnownProxies);
        Assert.Single(options.KnownIPNetworks);
        Assert.True(Trusts(options, "100.70.1.1"));
        Assert.False(Trusts(options, "10.1.2.3"));
    }

    [Fact]
    public void Proxies_and_networks_can_be_combined_and_written_as_arrays()
    {
        // 环境变量的数组写法：ForwardedHeaders__KnownProxies__0 / __1
        var options = ClientIpForwarding.CreateOptions(Config(
            ($"{ProxiesKey}:0", "10.1.2.3"), ($"{ProxiesKey}:1", "2001:db8::10"), ($"{NetworksKey}:0", "192.168.0.0/16"), (LimitKey, "2")));

        Assert.Equal(2, options.KnownProxies.Count);
        Assert.Single(options.KnownIPNetworks);
        Assert.Equal(2, options.ForwardLimit);
        Assert.True(Trusts(options, "10.1.2.3"));
        Assert.True(Trusts(options, "2001:db8::10"));
        Assert.True(Trusts(options, "192.168.7.7"));
        Assert.False(Trusts(options, "10.1.2.4"));
    }

    [Theory]
    [InlineData(ProxiesKey, "not-an-ip")]
    [InlineData(ProxiesKey, "10.0.0.0/8")] // 网段写进了单个代理的键
    [InlineData(ProxiesKey, "10.1.2.3, oops")]
    [InlineData(NetworksKey, "10.0.0.5")] // 缺前缀长度
    [InlineData(NetworksKey, "10.1.2.3/8")] // 基地址带主机位
    [InlineData(NetworksKey, "10.0.0.0/33")]
    [InlineData(NetworksKey, "nonsense")]
    public void Invalid_trusted_addresses_fail_fast_and_name_the_key_and_value(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ClientIpForwarding.CreateOptions(Config((key, value))));

        Assert.Contains(key, error.Message);
        Assert.Contains(value.Split(',', ';', ' ').Last(), error.Message);
    }

    [Fact]
    public void A_network_with_host_bits_is_rejected_instead_of_being_silently_widened()
    {
        // IPNetwork 自己会把 10.1.2.3/8 悄悄变成 10.0.0.0/8；信任边界上的配置不能这样替人纠错（把网段写宽了就多信任了一大片地址）
        var error = Assert.Throws<InvalidOperationException>(() => ClientIpForwarding.CreateOptions(Config((NetworksKey, "10.1.2.3/8"))));

        Assert.Contains("10.0.0.0/8", error.Message); // 提示规范写法，让人确认本意
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("10", 10)]
    [InlineData(" 3 ", 3)]
    public void Forward_limit_is_read_from_configuration(string value, int expected)
    {
        Assert.Equal(expected, ClientIpForwarding.CreateOptions(Config((LimitKey, value))).ForwardLimit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("11")]
    [InlineData("abc")]
    [InlineData("1.5")]
    public void Invalid_forward_limit_fails_fast(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ClientIpForwarding.CreateOptions(Config((LimitKey, value))));

        Assert.Contains(LimitKey, error.Message);
    }

    [Theory]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true", true)]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "TRUE", true)]
    [InlineData("FORWARDEDHEADERS_ENABLED", "true", true)]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "false", false)]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "1", false)] // 判据与 ASP.NET Core 自己的一致：只认 true
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "", false)]
    [InlineData("SOMETHING_ELSE", "true", false)]
    public void The_host_flag_is_detected_the_way_aspnetcore_detects_it(string key, string value, bool expected)
    {
        Assert.Equal(expected, ClientIpForwarding.IsHandledByHost(Config((key, value))));
    }

    [Fact]
    public void Without_the_host_flag_the_forwarding_is_the_sso_own()
    {
        Assert.False(ClientIpForwarding.IsHandledByHost(Config()));
    }

    #endregion

    #region 选项 → 真实中间件的行为

    [Fact]
    public async Task A_trusted_gateway_has_its_forwarded_client_address_honored()
    {
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "10.0.0.5", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("203.0.113.7"), remote);
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_set_the_client_address()
    {
        // 直连 SSO 的客户端（或不在可信范围内的代理）自带的 X-Forwarded-For 一律忽略
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "198.51.100.9", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("198.51.100.9"), remote);
    }

    [Fact]
    public async Task A_client_supplied_entry_does_not_override_the_one_the_gateway_appended()
    {
        // 客户端自己塞了 127.0.0.1，网关把真实地址追加在右边：默认只采信最靠近 SSO 的那一跳，左边的伪造值被忽略
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "10.0.0.5", forwardedFor: "127.0.0.1, 203.0.113.7");

        Assert.Equal(IPAddress.Parse("203.0.113.7"), remote);
    }

    [Theory]
    [InlineData(null, "10.0.0.9")] // 默认 ForwardLimit = 1：只往前走一跳
    [InlineData("2", "198.51.100.1")] // 两级可信代理（CDN + Ingress）：调大后继续往前走到真实客户端
    public async Task Forward_limit_controls_how_many_trusted_hops_are_walked(string? limit, string expected)
    {
        var configuration = limit is null ? Config() : Config((LimitKey, limit));

        var remote = await Forward(ClientIpForwarding.CreateOptions(configuration), peer: "10.0.0.5", forwardedFor: "198.51.100.1, 10.0.0.9");

        Assert.Equal(IPAddress.Parse(expected), remote);
    }

    [Fact]
    public async Task A_dual_stack_listener_reports_ipv4_peers_as_mapped_addresses_and_they_are_still_matched()
    {
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "::ffff:10.0.0.5", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("203.0.113.7"), remote);
    }

    [Fact]
    public async Task A_loopback_sidecar_is_trusted_by_default()
    {
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "::1", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("203.0.113.7"), remote);
    }

    [Fact]
    public async Task Configured_proxies_narrow_the_trust_to_exactly_those_addresses()
    {
        var options = ClientIpForwarding.CreateOptions(Config((ProxiesKey, "10.1.2.3")));

        Assert.Equal(IPAddress.Parse("203.0.113.7"), await Forward(options, peer: "10.1.2.3", forwardedFor: "203.0.113.7"));
        // 同一私网里的其它机器不再被信任，哪怕在默认网段内
        Assert.Equal(IPAddress.Parse("10.9.9.9"), await Forward(options, peer: "10.9.9.9", forwardedFor: "203.0.113.7"));
    }

    [Fact]
    public async Task A_request_without_the_header_keeps_the_peer_address()
    {
        var remote = await Forward(ClientIpForwarding.CreateOptions(Config()), peer: "10.0.0.5", forwardedFor: null);

        Assert.Equal(IPAddress.Parse("10.0.0.5"), remote);
    }

    [Fact]
    public async Task Scheme_and_host_forwarding_is_not_applied()
    {
        // 只转发 X-Forwarded-For：X-Forwarded-Proto / X-Forwarded-Host 决定 IS4 的 issuer 与跳转地址，网关配得不对会把整套 OIDC 搞坏
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("sso.internal");
        http.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        http.Request.Headers["X-Forwarded-Proto"] = "https";
        http.Request.Headers["X-Forwarded-Host"] = "evil.example";

        await NewMiddleware(ClientIpForwarding.CreateOptions(Config())).Invoke(http);

        Assert.Equal(IPAddress.Parse("203.0.113.7"), http.Connection.RemoteIpAddress);
        Assert.Equal("http", http.Request.Scheme);
        Assert.Equal("sso.internal", http.Request.Host.Value);
    }

    #endregion

    #region 管线接入

    [Fact]
    public async Task The_pipeline_restores_the_client_address_by_default()
    {
        var remote = await RunPipeline(Config(), peer: "10.0.0.5", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("203.0.113.7"), remote);
    }

    [Fact]
    public async Task The_pipeline_adds_nothing_when_the_host_already_handles_forwarded_headers()
    {
        // ASPNETCORE_FORWARDEDHEADERS_ENABLED=true 时 ASP.NET Core 宿主自己会加转发头中间件（并信任任意代理）：这里不重复添加。
        // 测试里没有宿主，所以直接看到的就是"SSO 没有自己改写地址"
        var remote = await RunPipeline(
            Config(("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true")), peer: "10.0.0.5", forwardedFor: "203.0.113.7");

        Assert.Equal(IPAddress.Parse("10.0.0.5"), remote);
    }

    [Fact]
    public void The_pipeline_fails_at_startup_on_a_bad_configuration()
    {
        var app = new ApplicationBuilder(new ServiceCollection().AddLogging().BuildServiceProvider());

        var error = Assert.Throws<InvalidOperationException>(() => app.UseClientIpForwarding(Config((ProxiesKey, "not-an-ip"))));

        Assert.Contains(ProxiesKey, error.Message);
    }

    [Fact]
    public void A_bad_configuration_is_not_even_read_when_the_host_handles_forwarded_headers()
    {
        var app = new ApplicationBuilder(new ServiceCollection().AddLogging().BuildServiceProvider());

        var returned = app.UseClientIpForwarding(Config(("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true"), (ProxiesKey, "not-an-ip")));

        Assert.Same(app, returned);
    }

    #endregion

    static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    static bool Trusts(ForwardedHeadersOptions options, string ip)
    {
        var address = IPAddress.Parse(ip);
        return options.KnownProxies.Contains(address) || options.KnownIPNetworks.Any(network => network.Contains(address));
    }

    static ForwardedHeadersMiddleware NewMiddleware(ForwardedHeadersOptions options) =>
        new(_ => Task.CompletedTask, NullLoggerFactory.Instance, Microsoft.Extensions.Options.Options.Create(options));

    static async Task<IPAddress?> Forward(ForwardedHeadersOptions options, string peer, string? forwardedFor)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor != null)
        {
            http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        await NewMiddleware(options).Invoke(http);
        return http.Connection.RemoteIpAddress;
    }

    static async Task<IPAddress?> RunPipeline(IConfiguration configuration, string peer, string? forwardedFor)
    {
        IPAddress? seen = null;
        var app = new ApplicationBuilder(new ServiceCollection().AddLogging().BuildServiceProvider());
        app.UseClientIpForwarding(configuration);
        app.Run(context =>
        {
            seen = context.Connection.RemoteIpAddress;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor != null)
        {
            http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        await app.Build()(http);
        return seen;
    }
}
