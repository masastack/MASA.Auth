using System.Net;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

internal static class LoginDevice
{
    /// <summary>
    /// 写进 PersistedGrant.Description 的设备描述：识别出的设备标签 + 登录时刻的来源 IP（格式见 <see cref="DeviceDescription"/>）。
    /// 没有 <paramref name="ip"/> 时输出与此前的纯标签格式完全一致；标签和 IP 都没有时返回 null。
    /// IP 是否可信取决于部署：SSO 在网关 / Ingress 之后时，要先经 <c>ClientIpForwarding</c> 把转发头里的客户端地址还原到
    /// <c>Connection.RemoteIpAddress</c>，否则这里拿到的是代理地址。
    /// </summary>
    internal static string? Description(string? ua, IPAddress? ip = null)
        => DeviceDescription.Format(Label(ua), FormatIp(ip));

    // Only persist recognized labels, never the raw, client-controlled header.
    internal static string? Label(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua) || ua.Length > 2048) return null;
        bool Has(string value) => ua.Contains(value, StringComparison.OrdinalIgnoreCase);
        var os = Has("Android") ? "Android" : Has("iPhone") ? "iPhone / iOS" : Has("iPad") ? "iPadOS" :
            Has("Windows NT") ? "Windows" : Has("Macintosh") ? "macOS" : Has("Linux") ? "Linux" : null;
        var agent = Has("Edg/") || Has("EdgA/") || Has("EdgiOS/") ? "Edge" : Has("OPR/") ? "Opera" :
            Has("Firefox/") || Has("FxiOS/") ? "Firefox" : Has("Chrome/") || Has("CriOS/") ? "Chrome" :
            Has("Safari/") && Has("Version/") ? "Safari" : Has("okhttp/") ? "OkHttp" : Has("CFNetwork/") ? "CFNetwork" : null;
        // Android UA may explicitly include e.g. "; Pixel 8 Build/AP2A...".
        // Reduced Chromium UAs and generic HTTP clients do not provide a model.
        string? model = null;
        var build = ua.IndexOf(" Build/", StringComparison.OrdinalIgnoreCase);
        if (os == "Android" && build > 0 && ua.LastIndexOf(';', build) is var separator && separator >= 0)
        {
            var candidate = ua[(separator + 1)..build].Trim();
            if (candidate.Length is >= 2 and <= 48 && candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.'))
                model = candidate;
        }
        var label = string.Join(" · ", new[] { model, agent, os }.Where(x => x != null));
        return label.Length == 0 ? null : label;
    }

    /// <summary>
    /// 来源 IP 的文本形式：IPv4 映射的 IPv6 地址（<c>::ffff:10.0.0.1</c>，双栈监听时 IPv4 客户端的常见形态）还原成 IPv4，
    /// 链路本地地址的 scope id（<c>%12</c>）丢弃——它只对本机有意义。没有地址（如 Unix socket）返回 null。
    /// </summary>
    internal static string? FormatIp(IPAddress? ip)
    {
        if (ip is null) return null;
        var text = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        var scope = text.IndexOf('%');
        return scope >= 0 ? text[..scope] : text;
    }
}
