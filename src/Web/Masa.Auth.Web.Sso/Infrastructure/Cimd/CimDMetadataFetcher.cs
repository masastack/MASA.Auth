// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Masa.Auth.Web.Sso.Infrastructure.Cimd;

public sealed class CimDFetchResult
{
    public bool Succeeded { get; init; }

    /// <summary>失败时是否为瞬时失败（网络错误/超时/上游 5xx/429）；false 表示终态失败。</summary>
    public bool IsTransient { get; init; }

    public string? Body { get; init; }

    public int? MaxAgeSeconds { get; init; }

    public bool NoStore { get; init; }

    public string? Error { get; init; }

    public static CimDFetchResult Ok(string body, int? maxAge, bool noStore) =>
        new() { Succeeded = true, Body = body, MaxAgeSeconds = maxAge, NoStore = noStore };

    public static CimDFetchResult Fail(bool transient, string error) =>
        new() { Succeeded = false, IsTransient = transient, Error = error };
}

/// <summary>
/// 出站 CIMD/JWKS JSON 抓取器：
/// - 禁止自动跟随重定向（MUST NOT，0 跳跟随，任何非 200 均视为失败）
/// - 不携带 Cookie / 凭据（UseCookies=false）
/// - 默认直连已验证公网非 special-use IP（ConnectCallback 防 DNS rebinding）
/// - 读取上限 5KB、总超时 5 秒（失败绝不缓存）
/// </summary>
public sealed class CimDMetadataFetcher : IDisposable
{
    const int MaxDocumentBytes = 5120; // 5KB（CIMD -03 SHOULD 推荐上限）
    const int FetchTotalTimeoutSeconds = 5; // 本地策略常量（规范未规定秒数）
    const int ConnectTimeoutSeconds = 3;

    readonly HttpClient _httpClient;
    readonly ILogger<CimDMetadataFetcher> _logger;

    public CimDMetadataFetcher(ILogger<CimDMetadataFetcher> logger)
    {
        _logger = logger;
        _httpClient = CreateHttpClient(CreateDefaultHandler());
    }

    /// <summary>测试用构造函数：注入自定义 handler 时跳过内置 ConnectCallback（SSRF 由单元测试直接测 SpecialUseIpGuard）。</summary>
    public CimDMetadataFetcher(HttpMessageHandler testHandler, ILogger<CimDMetadataFetcher> logger)
    {
        _logger = logger;
        _httpClient = CreateHttpClient(testHandler);
    }

    static HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // 总超时统一由 CancellationTokenSource 控制（连接+读取全预算）
        };
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PreAuthenticate = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = ConnectValidatedAsync
    };

    static async ValueTask<Stream> ConnectValidatedAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        if (!SpecialUseIpGuard.AreAllAddressesPublic(addresses))
        {
            throw new HttpRequestException("CIMD target resolves to special-use IP addresses.");
        }

        foreach (var ip in addresses)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception)
            {
                socket?.Dispose();
            }
        }
        throw new HttpRequestException("Unable to connect to validated target address.");
    }

    public async Task<CimDFetchResult> FetchJsonAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return CimDFetchResult.Fail(false, "URL must be absolute https URI");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(FetchTotalTimeoutSeconds));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            var status = (int)response.StatusCode;
            if (status != 200)
            {
                var transient = status >= 500 || status == 429 || status == 408;
                return CimDFetchResult.Fail(transient, $"upstream returned HTTP {status}");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.IsNullOrWhiteSpace(mediaType)
                || !mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                || (!mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                    && !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            {
                return CimDFetchResult.Fail(false, $"unsupported Content-Type: {mediaType ?? "<none>"}");
            }

            var body = await ReadLimitedStringAsync(response, cts.Token);
            if (body == null)
                return CimDFetchResult.Fail(false, "document exceeds maximum size of 5KB");

            ParseCacheHeaders(response, out var maxAge, out var noStore);
            return CimDFetchResult.Ok(body, maxAge, noStore);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return CimDFetchResult.Fail(true, "fetch timed out");
        }
        catch (HttpRequestException ex)
        {
            // 连接被拒绝/安全拦截不重试放行；网络不可达/超时类异常归瞬时失败
            var securityBlock = ex.Message.Contains("special-use IP", StringComparison.Ordinal);
            return CimDFetchResult.Fail(!securityBlock, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return CimDFetchResult.Fail(true, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected error fetching CIMD/JWKS URL (host {Host})", uri.Host);
            return CimDFetchResult.Fail(true, "unexpected fetch error");
        }
    }

    static async Task<string?> ReadLimitedStringAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct);
            if (read == 0) break;
            if (buffer.Length + read > MaxDocumentBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    static void ParseCacheHeaders(HttpResponseMessage response, out int? maxAgeSeconds, out bool noStore)
    {
        maxAgeSeconds = null;
        noStore = false;
        var cacheControl = response.Headers.TryGetValues("Cache-Control", out var values)
            ? string.Join(",", values).ToLowerInvariant()
            : "";
        if (cacheControl.Contains("no-store")) noStore = true;

        foreach (var part in cacheControl.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("max-age=", StringComparison.Ordinal)
                && int.TryParse(trimmed.Substring("max-age=".Length).Trim('"'), out var seconds))
            {
                maxAgeSeconds = seconds;
            }
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

/// <summary>
/// CIMD Client Identifier URL 语法校验（CIMD -03 §3）。返回 null 表示合法，否则返回错误原因。
/// </summary>
public static class ClientIdUrlValidator
{
    // 与 Program.cs InputLengthRestrictions.ClientId = 200 及 DB nvarchar(200) 对齐
    const int MaxClientIdUrlLength = 200;

    public static string? Validate(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return "client_id is empty";
        if (clientId.Length > MaxClientIdUrlLength) return "client_id URL exceeds maximum length";
        if (!clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "client_id must use https scheme";
        if (clientId.Contains('#')) return "client_id must not contain fragment";

        if (!Uri.TryCreate(clientId, UriKind.Absolute, out var uri)) return "client_id is not a valid absolute URI";
        if (!string.IsNullOrEmpty(uri.UserInfo) || clientId.Contains('@')) return "client_id must not contain userinfo";
        if (string.IsNullOrWhiteSpace(uri.Host)) return "client_id host is empty";

        // 按原始字符串取 scheme 后的 path 段（不允许仅根路径 "/"，也不允许空路径）
        var afterScheme = clientId.Substring("https://".Length);
        var slashIndex = afterScheme.IndexOf('/');
        var queryIndex = afterScheme.IndexOf('?');

        string rawPath;
        if (slashIndex < 0)
        {
            rawPath = "";
        }
        else if (queryIndex >= 0 && queryIndex < slashIndex)
        {
            rawPath = "";
        }
        else
        {
            var end = queryIndex >= 0 ? queryIndex : afterScheme.Length;
            rawPath = afterScheme.Substring(slashIndex, end - slashIndex);
        }

        if (string.IsNullOrEmpty(rawPath) || rawPath == "/")
            return "client_id URL must contain a path component other than '/'";

        var segments = rawPath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0) continue;
            // 先解码 %2e（不区分大小写）再判点段，防 %2e%2e / %2E 编码绕过
            var normalized = System.Text.RegularExpressions.Regex.Replace(
                segment, "%2e", ".", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (normalized is "." or "..")
                return "client_id path must not contain single-dot or double-dot segments";
            // 拒绝编码斜杠 %2f，防止服务端与中间代理解码层级不一致
            if (segment.IndexOf("%2f", StringComparison.OrdinalIgnoreCase) >= 0)
                return "client_id path must not contain encoded slash";
        }

        return null;
    }

    public static bool LooksLikeUrlClientId(string? clientId) =>
        !string.IsNullOrEmpty(clientId)
        && (clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || clientId.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// RFC 6890 special-use IP 判定（CIMD -03 §10.7：禁止向解析到 special-use IP 的目标发起服务端抓取）。
/// </summary>
public static class SpecialUseIpGuard
{
    static readonly (byte[] Network, int Prefix)[] V4Special =
    [
        (new byte[] { 0, 0, 0, 0 }, 8),
        (new byte[] { 10, 0, 0, 0 }, 8),
        (new byte[] { 127, 0, 0, 0 }, 8),
        (new byte[] { 169, 254, 0, 0 }, 16),
        (new byte[] { 172, 16, 0, 0 }, 12),
        (new byte[] { 192, 0, 0, 0 }, 24),
        (new byte[] { 192, 0, 2, 0 }, 24),
        (new byte[] { 192, 88, 99, 0 }, 24),
        (new byte[] { 192, 168, 0, 0 }, 16),
        (new byte[] { 198, 18, 0, 0 }, 15),
        (new byte[] { 198, 51, 100, 0 }, 24),
        (new byte[] { 203, 0, 113, 0 }, 24),
        (new byte[] { 224, 0, 0, 0 }, 4),
        (new byte[] { 240, 0, 0, 0 }, 4),
    ];

    static readonly (byte[] Network, int Prefix)[] V6Special =
    [
        (ParseV6("::"), 128),
        (ParseV6("::1"), 128),
        (ParseV6("::"), 96), // 拒绝 IPv4-compatible 旧式映射段（::127.0.0.1 等），避免绕过 IPv4 检查
        (ParseV6("64:ff9b::"), 96), // NAT64 知名前缀：统一拒绝防间接内网映射绕过
        (ParseV6("64:ff9b:1::"), 48),
        (ParseV6("100::"), 64),
        (ParseV6("2001::"), 23), // IETF 协议分配（含 Teredo 等）
        (ParseV6("2001:db8::"), 32),
        (ParseV6("2002::"), 16), // 6to4 已弃用，防经 6to4 内嵌 IPv4 绕过
        (ParseV6("fc00::"), 7),
        (ParseV6("fe80::"), 10),
        (ParseV6("ff00::"), 8),
    ];

    static byte[] ParseV6(string address) => IPAddress.Parse(address).GetAddressBytes();

    public static bool IsSpecialUse(IPAddress ip)
    {
        if (ip == null) return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                return IsSpecialUse(ip.MapToIPv4());
            }
            var bytes6 = ip.GetAddressBytes();
            return V6Special.Any(s => MatchesPrefix(bytes6, s.Network, s.Prefix));
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes4 = ip.GetAddressBytes();
            return V4Special.Any(s => MatchesPrefix(bytes4, s.Network, s.Prefix));
        }

        return true;
    }

    /// <summary>只有全部解析结果均为非 special-use 公网 IP 且列表非空才返回 true。</summary>
    public static bool AreAllAddressesPublic(IReadOnlyCollection<IPAddress> addresses) =>
        addresses is { Count: > 0 } && addresses.All(ip => !IsSpecialUse(ip));

    static bool MatchesPrefix(ReadOnlySpan<byte> address, ReadOnlySpan<byte> network, int prefixBits)
    {
        var fullBytes = prefixBits / 8;
        var remainingBits = prefixBits % 8;
        if (fullBytes > 0 && !address.Slice(0, fullBytes).SequenceEqual(network.Slice(0, fullBytes)))
            return false;
        if (remainingBits == 0) return true;
        var mask = (byte)(0xFF << (8 - remainingBits));
        return (address[fullBytes] & mask) == (network[fullBytes] & mask);
    }
}
