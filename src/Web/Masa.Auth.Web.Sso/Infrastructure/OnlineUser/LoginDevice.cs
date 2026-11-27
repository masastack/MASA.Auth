using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

internal static class LoginDevice
{
    // Only persist recognized labels, never the raw, client-controlled header.
    internal static string? Description(string? ua)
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
        return label.Length == 0 ? null : OnlineUserConsts.DeviceDescriptionPrefix + label;
    }
}
