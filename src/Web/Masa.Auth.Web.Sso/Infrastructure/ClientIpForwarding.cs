// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Masa.Auth.Web.Sso.Infrastructure;

/// <summary>
/// 还原真实客户端 IP：SSO 在网关 / Ingress 之后时，<c>Connection.RemoteIpAddress</c> 是代理的地址，
/// 在线用户会话里记录的登录 IP（<see cref="OnlineUser.LoginDevice"/>）和 Diagnostics 页面的"仅本机访问"判断都读它。
/// 这里在管线最前面加 ASP.NET Core 的 <c>UseForwardedHeaders</c>，把可信代理发来的 <c>X-Forwarded-For</c> 还原成 <c>RemoteIpAddress</c>。
///
/// 和一般的"开 ForwardedHeaders"做法有三点不同，都是为了不影响 IS4：
/// ① 只转发 <c>X-Forwarded-For</c>，不碰 scheme / host / prefix——IS4 的 issuer 与跳转地址由它们决定，网关配得不对会把整套 OIDC 搞坏；
/// ② 默认 <c>ForwardLimit = 1</c>，只信任最靠近 SSO 的那一跳追加的值：客户端自己塞进头里的值在更左边，会被忽略；
/// ③ 只信任配置的代理：默认回环 + 私网段，生产应收窄成网关的真实地址。
///
/// <b>前提</b>：网关必须<b>追加或覆盖</b> <c>X-Forwarded-For</c>，不能原样透传客户端自带的头——否则最靠近 SSO 的那个值就是客户端伪造的。
/// 网关没有转发该头时，记录的是网关地址（不会出错，只是没有价值）。
///
/// 宿主已经处理时不重复：设置了 <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED=true</c>，ASP.NET Core 会自动加转发头中间件
/// （转发 X-Forwarded-For 与 X-Forwarded-Proto，并信任任意代理），此时 <c>RemoteIpAddress</c> 本来就已经是真实地址，这里什么都不加。
///
/// 配置（appsettings.json 或环境变量，数组写法与逗号 / 分号分隔的单行写法都支持）：
/// <code>
/// ForwardedHeaders__KnownProxies=10.1.2.3,10.1.2.4      # 可信代理 IP
/// ForwardedHeaders__KnownNetworks=10.1.0.0/16           # 可信网段（CIDR，基地址不能带主机位）
/// ForwardedHeaders__ForwardLimit=2                      # CDN + Ingress 等多级可信代理时调大，默认 1
/// </code>
/// 两个列表都不配 → 信任回环与私网段（<see cref="DefaultTrustedNetworks"/>）；配了任意一个 → 只信任配置的这些（默认值不再生效，
/// 要保留回环请把 <c>127.0.0.0/8</c> 写进去）。配置有误直接启动失败。
/// </summary>
public static class ClientIpForwarding
{
    public const string SectionName = "ForwardedHeaders";
    public const string KnownProxiesKey = SectionName + ":KnownProxies";
    public const string KnownNetworksKey = SectionName + ":KnownNetworks";
    public const string ForwardLimitKey = SectionName + ":ForwardLimit";

    /// <summary>一条转发链上可信代理的跳数上限。大于它几乎一定是配置笔误。</summary>
    public const int MaxForwardLimit = 10;

    /// <summary>未配置可信代理时信任的网段：回环与私网（RFC 1918 的三段 + IPv6 唯一本地地址）。</summary>
    public static readonly IReadOnlyList<string> DefaultTrustedNetworks = new[]
    {
        "127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"
    };

    static readonly char[] ValueSeparators = { ',', ';', ' ', '\t', '\r', '\n' };

    /// <summary>
    /// 宿主是否已经按 <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> 加了转发头中间件。判据与 ASP.NET Core 自己的一致（值等于 true，不区分大小写）；
    /// 两种键名都认：带前缀的环境变量原样出现在配置里，去前缀的形式是宿主配置的键。
    /// </summary>
    public static bool IsHandledByHost(IConfiguration configuration) =>
        IsTrue(configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]) || IsTrue(configuration["FORWARDEDHEADERS_ENABLED"]);

    /// <summary>按配置构造转发头选项（只转发 X-Forwarded-For）。配置有误抛 <see cref="InvalidOperationException"/>，消息指明配置键与值。</summary>
    public static ForwardedHeadersOptions CreateOptions(IConfiguration configuration)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            ForwardLimit = ReadForwardLimit(configuration)
        };

        // ForwardedHeadersOptions 自带的默认（只信回环）整个换掉：缺省 = 回环 + 私网，配了就只信配置的
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        var proxies = ReadList(configuration, KnownProxiesKey);
        var networks = ReadList(configuration, KnownNetworksKey);
        if (proxies.Count == 0 && networks.Count == 0)
        {
            networks = DefaultTrustedNetworks.ToList();
        }

        foreach (var proxy in proxies)
        {
            if (!IPAddress.TryParse(proxy, out var address))
            {
                throw Invalid(KnownProxiesKey, proxy, "not an IP address");
            }

            options.KnownProxies.Add(address);
        }

        foreach (var network in networks)
        {
            if (!TryParseNetwork(network, out var parsed, out var reason))
            {
                throw Invalid(KnownNetworksKey, network, reason);
            }

            options.KnownIPNetworks.Add(parsed);
        }

        return options;
    }

    // 带命名空间：Microsoft.AspNetCore.HttpOverrides 里还有一个已过时的同名类型
    static bool TryParseNetwork(string text, out System.Net.IPNetwork network, out string reason)
    {
        reason = "not a CIDR network such as 10.0.0.0/8";
        if (!System.Net.IPNetwork.TryParse(text, out network))
        {
            return false;
        }

        // IPNetwork 会悄悄抹掉主机位（10.1.2.3/8 变成 10.0.0.0/8）。这是信任边界上的配置，不能替写错的人"纠错"：
        // 把网段写得比本意宽，等于多信任了一大片地址，所以按原样报出来，让人确认
        if (!IPAddress.TryParse(text[..text.IndexOf('/')], out var written) || !written.Equals(network.BaseAddress))
        {
            reason = $"the base address has host bits set, write it as {network} if that is what you mean";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 在管线里加转发头中间件；宿主已经处理（<see cref="IsHandledByHost"/>）时什么都不加。
    /// 必须放在管线最前面：异常处理、HTTPS 重定向、IS4 与认证都可能读取 <c>RemoteIpAddress</c>。
    /// </summary>
    public static IApplicationBuilder UseClientIpForwarding(this IApplicationBuilder app, IConfiguration configuration)
    {
        var logger = app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ClientIpForwarding));
        if (IsHandledByHost(configuration))
        {
            logger?.LogInformation("Forwarded headers are handled by the host (ASPNETCORE_FORWARDEDHEADERS_ENABLED), the SSO does not add its own");
            return app;
        }

        var options = CreateOptions(configuration);
        logger?.LogInformation(
            "Forwarding X-Forwarded-For only (limit {Limit}) from {Proxies} trusted proxy address(es) and {Networks} trusted network(s)",
            options.ForwardLimit, options.KnownProxies.Count, options.KnownIPNetworks.Count);
        return app.UseForwardedHeaders(options);
    }

    static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    static int ReadForwardLimit(IConfiguration configuration)
    {
        var text = configuration[ForwardLimitKey];
        if (string.IsNullOrWhiteSpace(text))
        {
            return 1;
        }

        if (!int.TryParse(text, out var limit) || limit < 1 || limit > MaxForwardLimit)
        {
            throw Invalid(ForwardLimitKey, text, $"must be an integer between 1 and {MaxForwardLimit}");
        }

        return limit;
    }

    static List<string> ReadList(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var values = section.GetChildren().Select(child => child.Value).ToList();
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            values.AddRange(section.Value.Split(ValueSeparators, StringSplitOptions.RemoveEmptyEntries));
        }

        return values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();
    }

    static InvalidOperationException Invalid(string key, string value, string reason) =>
        new($"{key} contains an invalid value '{value}': {reason}.");
}
