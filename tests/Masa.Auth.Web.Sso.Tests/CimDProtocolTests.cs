// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

public class CimDUrlAndSsrfTests
{
    [Theory]
    [InlineData("https://client.example.com/oauth-client", true)]
    [InlineData("https://client.example.com:8443/oauth-client", true)]
    [InlineData("https://client.example.com/oauth-client?env=dev", true)] // query SHOULD NOT 而非 MUST NOT
    [InlineData("http://client.example.com/oauth-client", false)] // 必须 https
    [InlineData("https://example.com", false)] // 无路径
    [InlineData("https://example.com/", false)] // 仅根路径 "/" 被 -03 禁止
    [InlineData("https://example.com/./client", false)]
    [InlineData("https://example.com/a/../client", false)]
    [InlineData("https://example.com/%2e%2e/client", false)] // 编码点段绕过
    [InlineData("https://example.com/%2E/client", false)]
    [InlineData("https://example.com/a%2fb", false)] // 编码斜杠
    [InlineData("https://user:pass@example.com/client", false)] // userinfo 禁止
    [InlineData("https://example.com/client#frag", false)] // fragment 禁止
    [InlineData("https://example.com/client", true)]
    public void ClientIdUrl_rules_match_cimd_minus03(string url, bool expectedValid)
    {
        var err = ClientIdUrlValidator.Validate(url);
        if (expectedValid) Assert.Null(err);
        else Assert.NotNull(err);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1.2.3", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)] // 云元数据
    [InlineData("0.0.0.0", true)]
    [InlineData("192.0.2.5", true)]
    [InlineData("198.18.0.1", true)]
    [InlineData("198.51.100.1", true)]
    [InlineData("203.0.113.1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)] // IPv4-mapped IPv6 loopback
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("2606:4700:4700::1111", false)]
    public void SpecialUseIpGuard_blocks_rfc6890_special_ranges(string ip, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, SpecialUseIpGuard.IsSpecialUse(IPAddress.Parse(ip)));
    }

    [Fact]
    public void Mixed_public_and_private_dns_results_are_rejected()
    {
        Assert.False(SpecialUseIpGuard.AreAllAddressesPublic(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("127.0.0.1") }));
        Assert.True(SpecialUseIpGuard.AreAllAddressesPublic(new[] { IPAddress.Parse("8.8.8.8") }));
        Assert.False(SpecialUseIpGuard.AreAllAddressesPublic(Array.Empty<IPAddress>()));
    }
}

public class CimDMetadataParserTests
{
    const string ClientUrl = "https://client.example.com/.well-known/oauth-client.json";
    static readonly string[] Ceiling = { "mcp.hr.read", "mcp.hr.write", "mcp.msg.send" };

    static string ValidNoneJson(string extra = "", string scope = "") => $$"""
        {
          "client_id": "{{ClientUrl}}",
          "client_name": "Test MCP Client",
          "redirect_uris": ["https://client.example.com/callback", "http://127.0.0.1:3000/callback"],
          "grant_types": ["authorization_code"],
          "response_types": ["code"],
          "token_endpoint_auth_method": "none"
          {{(scope.Length > 0 ? $", \"scope\": \"{scope}\"" : "")}}
          {{extra}}
        }
        """;

    [Fact]
    public void Valid_none_metadata_builds_hardened_temporary_client()
    {
        var result = CimDMetadataParser.ParseMetadata(ValidNoneJson(), ClientUrl, ClientUrl, Ceiling);
        Assert.True(result.Succeeded, result.Error);
        var entry = result.Entry!;
        Assert.Equal("none", entry.TokenEndpointAuthMethod);

        var client = entry.ToIs4Client();
        Assert.True(client.RequirePkce);
        Assert.False(client.AllowPlainTextPkce);
        Assert.False(client.RequireClientSecret);
        Assert.False(client.AllowOfflineAccess);
        Assert.False(client.AllowRememberConsent);
        Assert.True(client.RequireConsent);
        Assert.True(client.IncludeJwtId);
        Assert.Equal(300, client.AccessTokenLifetime);
        Assert.Equal(new[] { "authorization_code" }, client.AllowedGrantTypes);
        Assert.Empty(client.ClientSecrets);
        Assert.True(CimDClientMarker.IsDynamicCimd(client));

        // 每次返回独立实例
        Assert.NotSame(client, entry.ToIs4Client());
    }

    [Fact]
    public void Missing_auth_fields_defaults_to_none_not_client_secret_basic()
    {
        var json = """{"client_id":"https://client.example.com/.well-known/oauth-client.json","client_name":"c","redirect_uris":["https://client.example.com/cb"]}""";
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("none", result.Entry!.TokenEndpointAuthMethod);
    }

    [Theory]
    [InlineData("client_secret_basic")]
    [InlineData("client_secret_post")]
    [InlineData("client_secret_jwt")]
    public void Symmetric_only_auth_is_rejected_and_never_downgraded_to_none(string method)
    {
        var json = ValidNoneJson().Replace("\"token_endpoint_auth_method\": \"none\"", $"\"token_endpoint_auth_method\": \"{method}\"");
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Plural_and_singular_auth_methods_mismatch_is_rejected()
    {
        var json = ValidNoneJson("\"token_endpoint_auth_methods_supported\": [\"none\", \"private_key_jwt\"]")
            .Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"client_secret_basic\"");
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Both_plural_and_singular_absent_fall_back_and_client_secret_field_is_rejected()
    {
        var withSecret = ValidNoneJson(", \"client_secret\": \"s3cr3t\"");
        Assert.False(CimDMetadataParser.ParseMetadata(withSecret, ClientUrl, ClientUrl, Ceiling).Succeeded);
    }

    [Fact]
    public void Client_id_colon443_normalization_difference_is_rejected_by_ordinal_comparison()
    {
        var urlWithPort = "https://client.example.com:443/.well-known/oauth-client.json";
        var json = ValidNoneJson().Replace(ClientUrl, urlWithPort);
        // 文档 client_id 带 :443 而请求 URL 不带 → 三方 Ordinal 不等拒绝（AS MUST NOT 规范化）
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.False(result.Succeeded);
    }

    [Theory]
    [InlineData("grant_types", "\"grant_types\": [\"client_credentials\"]")]
    [InlineData("response_types", "\"response_types\": [\"token\"]")]
    public void Empty_grant_or_response_intersection_is_rejected(string field, string replacement)
    {
        var json = field == "grant_types"
            ? ValidNoneJson().Replace("\"grant_types\": [\"authorization_code\"]", replacement)
            : ValidNoneJson().Replace("\"response_types\": [\"code\"]", replacement);
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.False(result.Succeeded);
    }

    [Theory]
    [InlineData("http://public.example.com/cb", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://127.0.0.1:3000/callback", true)]
    [InlineData("http://localhost:8080/cb", true)]
    public void Redirect_uri_scheme_rules_enforced(string uri, bool allowed)
    {
        var json = ValidNoneJson().Replace("https://client.example.com/callback", uri);
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.Equal(allowed, result.Succeeded);
    }

    [Fact]
    public void Jwks_and_jwks_uri_together_or_private_jwk_are_rejected()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pubJwk = Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new Microsoft.IdentityModel.Tokens.RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        pubJwk.Alg = "RS256";
        var pubJson = JsonSerializer.Serialize(pubJwk);

        var bothJson = ValidNoneJson($", \"jwks\": {pubJson}, \"jwks_uri\": \"https://client.example.com/jwks.json\"")
            .Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"private_key_jwt\"");
        Assert.False(CimDMetadataParser.ParseMetadata(bothJson, ClientUrl, ClientUrl, Ceiling).Succeeded);

        // 含私钥参数 d 的 JWK
        var privParams = rsa.ExportParameters(includePrivateParameters: true);
        var privJwk = Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new Microsoft.IdentityModel.Tokens.RsaSecurityKey(privParams) { KeyId = "k1" });
        var privJson = JsonSerializer.Serialize(privJwk);
        Assert.Contains("\"d\"", privJson);
        var privJwkDoc = ValidNoneJson($", \"jwks\": {{\"keys\":[{privJson}]}}")
            .Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"private_key_jwt\"");
        Assert.False(CimDMetadataParser.ParseMetadata(privJwkDoc, ClientUrl, ClientUrl, Ceiling).Succeeded);
    }

    [Fact]
    public void Valid_private_key_jwt_with_inline_jwks_selects_confidential_client()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pubJwk = Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new Microsoft.IdentityModel.Tokens.RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        var pubJson = JsonSerializer.Serialize(pubJwk);

        var json = ValidNoneJson($", \"jwks\": {{\"keys\":[{pubJson}]}}")
            .Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"private_key_jwt\"");
        var result = CimDMetadataParser.ParseMetadata(json, ClientUrl, ClientUrl, Ceiling);
        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.NeedsJwks);

        var client = result.Entry!.ToIs4Client();
        Assert.True(client.RequireClientSecret);
        Assert.Single(client.ClientSecrets);
        Assert.Equal("JWK", client.ClientSecrets.First().Type);
        Assert.Equal(client.ClientSecrets.First().Value, result.Entry!.JwkPublicJsonList.Single());
    }

    [Fact]
    public void Private_key_jwt_without_keys_fails_but_jwks_uri_flow_works()
    {
        var noKey = ValidNoneJson().Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"private_key_jwt\"");
        Assert.False(CimDMetadataParser.ParseMetadata(noKey, ClientUrl, ClientUrl, Ceiling).Succeeded);

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pubJwk = Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new Microsoft.IdentityModel.Tokens.RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        var jwksDoc = "{\"keys\":[" + JsonSerializer.Serialize(pubJwk) + "]}";

        var withUri = ValidNoneJson(", \"jwks_uri\": \"https://client.example.com/jwks.json\"")
            .Replace("\"token_endpoint_auth_method\": \"none\"", "\"token_endpoint_auth_method\": \"private_key_jwt\"");
        var partial = CimDMetadataParser.ParseMetadata(withUri, ClientUrl, ClientUrl, Ceiling);
        Assert.True(partial.NeedsJwks, partial.Error);

        var completed = CimDMetadataParser.ApplyJwksDocument(partial.Entry!, jwksDoc);
        Assert.True(completed.Succeeded, completed.Error);
        Assert.Single(completed.Entry!.JwkPublicJsonList);
    }

    [Fact]
    public void Scope_field_narrows_allowed_scope_ceiling()
    {
        var result = CimDMetadataParser.ParseMetadata(ValidNoneJson(scope: "mcp.hr.read"), ClientUrl, ClientUrl, Ceiling);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(new[] { "mcp.hr.read" }, result.Entry!.AllowedScopes);
    }

    [Fact]
    public void Missing_scope_declaration_does_not_grant_full_ceiling_and_non_allowlisted_scopes_are_filtered()
    {
        // 文档未写 scope：绝不默认给全量 ceiling（ceiling 含 openid 时最小给 openid，否则空）
        var withoutScope = CimDMetadataParser.ParseMetadata(ValidNoneJson(), ClientUrl, ClientUrl, Ceiling);
        Assert.True(withoutScope.Succeeded, withoutScope.Error);
        Assert.Empty(withoutScope.Entry!.AllowedScopes);

        var withOpenIdCeiling = CimDMetadataParser.ParseMetadata(
            ValidNoneJson(), ClientUrl, ClientUrl, new[] { "openid", "mcp.hr.read", "admin.internal" });
        Assert.Equal(new[] { "openid" }, withOpenIdCeiling.Entry!.AllowedScopes);

        // 自声明非白名单 scope（如管理后台 scope）被过滤掉，不会进入临时 Client.AllowedScopes
        var escalate = CimDMetadataParser.ParseMetadata(
            ValidNoneJson(scope: "admin.internal mcp.hr.read"), ClientUrl, ClientUrl, new[] { "mcp.hr.read" });
        Assert.True(escalate.Succeeded, escalate.Error);
        Assert.Equal(new[] { "mcp.hr.read" }, escalate.Entry!.AllowedScopes);
        Assert.DoesNotContain("admin.internal", escalate.Entry.ToIs4Client().AllowedScopes);
    }
}

public class CimDMetadataFetcherTests
{
    sealed class StubHttpHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int Calls { get; private set; }

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responder(request));
        }
    }

    static CimDMetadataFetcher NewFetcher(HttpMessageHandler handler) =>
        new(handler, NullLogger<CimDMetadataFetcher>.Instance);

    [Fact]
    public async Task Http_302_is_not_followed_and_invokes_origin_only_once()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://169.254.169.254/latest/meta-data") }
        });
        using var fetcher = NewFetcher(handler);

        var result = await fetcher.FetchJsonAsync("https://client.example.com/meta.json");

        Assert.False(result.Succeeded);
        Assert.Equal(1, handler.Calls); // 0 跳跟随：只发了一次请求
    }

    [Theory]
    [InlineData("text/html", "<html>not json</html>", false)]
    [InlineData("application/json; charset=utf-8", "{\"a\":1}", true)]
    [InlineData("application/oauth-client-metadata+json", "{\"a\":1}", true)]
    public async Task Content_type_json_family_is_enforced(string contentType, string body, bool expectedOk)
    {
        var handler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body))
            };
            resp.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            return resp;
        });
        using var fetcher = NewFetcher(handler);

        var result = await fetcher.FetchJsonAsync("https://client.example.com/meta.json");
        Assert.Equal(expectedOk, result.Succeeded);
    }

    [Fact]
    public async Task Body_larger_than_5kb_is_rejected_even_if_content_length_lies()
    {
        var big = new string('a', 8192);
        var handler = new StubHttpHandler(_ =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(big));
            content.Headers.ContentLength = 100; // 谎报长度，读取必须按实际字节限制
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var fetcher = NewFetcher(handler);

        var result = await fetcher.FetchJsonAsync("https://client.example.com/meta.json");
        Assert.False(result.Succeeded);
        Assert.False(result.IsTransient);
    }

    [Fact]
    public async Task Cache_control_max_age_and_no_store_are_parsed()
    {
        var handler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json")
            };
            resp.Headers.TryAddWithoutValidation("Cache-Control", "max-age=1200");
            return resp;
        });
        using var fetcher = NewFetcher(handler);

        var result = await fetcher.FetchJsonAsync("https://client.example.com/meta.json");
        Assert.True(result.Succeeded);
        Assert.Equal(1200, result.MaxAgeSeconds);
    }

    [Fact]
    public async Task Non_https_url_is_rejected_without_network_call()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var fetcher = NewFetcher(handler);

        var result = await fetcher.FetchJsonAsync("http://client.example.com/meta.json");
        Assert.False(result.Succeeded);
        Assert.Equal(0, handler.Calls);
    }
}

public class CimDOutboundRateLimiterTests
{
    sealed class FakeTimeProvider : TimeProvider
    {
        DateTimeOffset _now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    class RedisStringsDbProxy : DispatchProxy
    {
        public readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);
        public int WriteCount;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "StringGetAsync")
            {
                var key = args![0]!.ToString()!;
                lock (Values)
                    return Task.FromResult(Values.TryGetValue(key, out var v) ? (StackExchange.Redis.RedisValue)v : StackExchange.Redis.RedisValue.Null);
            }
            if (targetMethod?.Name == "StringSetAsync")
            {
                var key = args![0]!.ToString()!;
                var val = args[1]!.ToString()!;
                lock (Values)
                {
                    Values[key] = val;
                    WriteCount++;
                }
                return Task.FromResult(true);
            }
            return null;
        }
    }

    class RedisStringsMuxProxy : DispatchProxy
    {
        public StackExchange.Redis.IDatabase? Db;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Db;
    }

    static (CimDMetadataResolver Resolver, RedisStringsDbProxy Cache) CreateResolver(
        CimDMetadataFetcher fetcher, ICimDOutboundRateLimiter limiter)
    {
        var idb = DispatchProxy.Create<StackExchange.Redis.IDatabase, RedisStringsDbProxy>();
        var dbProxy = (RedisStringsDbProxy)(object)idb;
        var mux = DispatchProxy.Create<StackExchange.Redis.IConnectionMultiplexer, RedisStringsMuxProxy>();
        ((RedisStringsMuxProxy)(object)mux).Db = idb;

        var resources = new IdentityServer4.Models.Resources
        {
            ApiScopes = new List<IdentityServer4.Models.ApiScope> { new("mcp.hr.read"), new("course.order.read"), new("mcp.not.in.catalog") },
            IdentityResources = new List<IdentityServer4.Models.IdentityResource> { new IdentityServer4.Models.IdentityResources.OpenId() }
        };
        var resourceStore = new TestResourceStore(resources);
        var resolver = new CimDMetadataResolver(fetcher, mux, resourceStore, limiter, NullLogger<CimDMetadataResolver>.Instance,
            new StubMcpResourceCatalog("mcp.hr.read", "course.order.read"));
        return (resolver, dbProxy);
    }

    sealed class CountingJsonHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public int Calls;
        public List<string> RequestedHosts { get; } = new();

        public CountingJsonHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            lock (RequestedHosts) RequestedHosts.Add(request.RequestUri!.Host);
            return Task.FromResult(_respond(request));
        }
    }

    static HttpResponseMessage JsonResponse(string body, string? cacheControl = null)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (cacheControl != null) resp.Headers.TryAddWithoutValidation("Cache-Control", cacheControl);
        return resp;
    }

    static string ClientDoc(string url, string scope = "mcp.hr.read", string? jwksUri = null)
    {
        var jwksPart = jwksUri != null ? $", \"jwks_uri\": \"{jwksUri}\"" : "";
        var auth = jwksUri != null ? "private_key_jwt" : "none";
        return $$"""
            {
              "client_id": "{{url}}",
              "client_name": "Rate Limited Client",
              "redirect_uris": ["https://client.example.com/cb"],
              "grant_types": ["authorization_code"],
              "response_types": ["code"],
              "token_endpoint_auth_method": "{{auth}}",
              "scope": "{{scope}}"
              {{jwksPart}}
            }
            """;
    }

    [Fact]
    public void RateLimiter_allows_30_per_window_per_host_and_resets_after_60s()
    {
        var clock = new FakeTimeProvider();
        var limiter = new CimDOutboundRateLimiter(clock);

        for (var i = 0; i < CimDOutboundRateLimiter.PermitLimit; i++)
        {
            Assert.True(limiter.TryAcquire($"https://A.example.com/client-{i}.json"), $"request {i} should be allowed");
        }
        Assert.False(limiter.TryAcquire("https://a.example.com/extra.json"));
        Assert.False(limiter.TryAcquire("https://a.example.com:8443/extra-port.json")); // 同一域名不同端口共用同一 host 配额

        // 不同 host 不受影响
        Assert.True(limiter.TryAcquire("https://other.example.com/client.json"));

        // 窗口内推进 59s 仍拒绝，满 60s 后窗口重置恢复
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(limiter.TryAcquire("https://a.example.com/still-limited.json"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(limiter.TryAcquire("https://a.example.com/recovered.json"));
    }

    [Fact]
    public async Task RateLimiter_concurrent_acquisition_never_exceeds_30()
    {
        var limiter = new CimDOutboundRateLimiter(new FakeTimeProvider());
        var allowed = 0;
        var tasks = Enumerable.Range(0, 100).Select(_ => Task.Run(() =>
        {
            if (limiter.TryAcquire("https://concurrent.example.com/c.json")) Interlocked.Increment(ref allowed);
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(CimDOutboundRateLimiter.PermitLimit, allowed);
    }

    [Fact]
    public async Task CIMD_scope_ceiling_uses_resource_catalog_not_mcp_prefix()
    {
        const string url = "https://scope-ceiling.example.com/meta.json";
        var doc = ClientDoc(url, scope: "course.order.read mcp.hr.read mcp.not.in.catalog admin.internal");
        var handler = new CountingJsonHandler(_ => JsonResponse(doc, "no-store"));
        using var fetcher = new CimDMetadataFetcher(handler, NullLogger<CimDMetadataFetcher>.Instance);
        var (resolver, _) = CreateResolver(fetcher, new CimDOutboundRateLimiter(new FakeTimeProvider()));

        var result = await resolver.ResolveAsync(url);

        Assert.True(result.Success, result.Error);
        var allowed = result.Entry!.AllowedScopes;
        Assert.Contains("course.order.read", allowed); // 非 mcp. 前缀但在 MCP 资源目录中 → 允许
        Assert.Contains("mcp.hr.read", allowed);
        Assert.DoesNotContain("mcp.not.in.catalog", allowed); // mcp. 前缀但不在目录中 → 不允许
        Assert.DoesNotContain("admin.internal", allowed);
    }

    [Fact]
    public async Task Resolver_returns_transient_failure_on_31st_fetch_without_calling_origin_or_writing_cache()
    {
        const string url = "https://ratelimit-client.example.com/meta.json";
        var httpHandler = new CountingJsonHandler(_ => JsonResponse(ClientDoc(url), "no-store"));
        using var trackedFetcher = new CimDMetadataFetcher(httpHandler, NullLogger<CimDMetadataFetcher>.Instance);

        var limiter = new CimDOutboundRateLimiter(new FakeTimeProvider());
        var (resolver, cache) = CreateResolver(trackedFetcher, limiter);

        for (var i = 0; i < CimDOutboundRateLimiter.PermitLimit; i++)
        {
            var ok = await resolver.ResolveAsync(url);
            Assert.True(ok.Success, ok.Error);
        }
        Assert.Equal(CimDOutboundRateLimiter.PermitLimit, httpHandler.Calls);
        Assert.Equal(0, cache.WriteCount); // no-store 不写缓存，后续请求仍需真实出站

        var limited = await resolver.ResolveAsync(url);
        Assert.False(limited.Success);
        Assert.True(limited.IsTransient); // 瞬时失败语义（token 端映射 HTTP 503 + invalid_client）
        Assert.Equal(CimDOutboundRateLimiter.PermitLimit, httpHandler.Calls); // 超限未发出站请求
        Assert.Equal(0, cache.WriteCount); // 超限失败未写任何缓存
    }

    [Fact]
    public async Task Resolver_positive_cache_hit_does_not_consume_quota_and_is_not_blocked_by_full_host_bucket()
    {
        const string cachedUrl = "https://cache-first.example.com/meta.json";
        var cacheableDoc = ClientDoc(cachedUrl, scope: "mcp.hr.read");
        var handler = new CountingJsonHandler(_ => JsonResponse(cacheableDoc, "max-age=600"));
        using var fetcher = new CimDMetadataFetcher(handler, NullLogger<CimDMetadataFetcher>.Instance);
        var limiter = new CimDOutboundRateLimiter(new FakeTimeProvider());
        var (resolver, cache) = CreateResolver(fetcher, limiter);

        // 第 1 次真实出站并写入正缓存（消耗 1 次配额）
        var first = await resolver.ResolveAsync(cachedUrl);
        Assert.True(first.Success, first.Error);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, cache.WriteCount);

        // 把该 host 剩余配额打满（29 次）
        for (var i = 0; i < CimDOutboundRateLimiter.PermitLimit - 1; i++)
            Assert.True(limiter.TryAcquire(cachedUrl));

        // host 已满额，但命中正缓存的读取仍直接成功、不发出站请求、不触发限流
        var fromCache = await resolver.ResolveAsync(cachedUrl);
        Assert.True(fromCache.Success, fromCache.Error);
        Assert.Equal(1, handler.Calls);

        // 同 host 未缓存的新 URL 则被限流拦截（确认桶确实满了）
        var newUrlLimited = await resolver.ResolveAsync("https://cache-first.example.com/other.json");
        Assert.False(newUrlLimited.Success);
        Assert.True(newUrlLimited.IsTransient);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Resolver_jwks_uri_outbound_respects_its_target_host_bucket()
    {
        const string clientUrl = "https://jwks-limit-client.example.com/meta.json";
        const string jwksUrl = "https://external-jwks.example.com/keys.json";
        var clock = new FakeTimeProvider();
        var limiter = new CimDOutboundRateLimiter(clock);

        // 预先把 jwks_uri 所在 host 的出站配额打满
        for (var i = 0; i < CimDOutboundRateLimiter.PermitLimit; i++)
            Assert.True(limiter.TryAcquire(jwksUrl));
        Assert.False(limiter.TryAcquire(jwksUrl));

        var handler = new CountingJsonHandler(_ => JsonResponse(ClientDoc(clientUrl, jwksUri: jwksUrl), "max-age=600"));
        using var fetcher = new CimDMetadataFetcher(handler, NullLogger<CimDMetadataFetcher>.Instance);
        var (resolver, cache) = CreateResolver(fetcher, limiter);

        var result = await resolver.ResolveAsync(clientUrl);
        Assert.False(result.Success);
        Assert.True(result.IsTransient);
        Assert.Equal(1, handler.Calls); // 只抓取了 CIMD 文档，超限的 jwks_uri 未出站
        Assert.Equal(new[] { "jwks-limit-client.example.com" }, handler.RequestedHosts);
        Assert.Equal(0, cache.WriteCount); // 失败结果不写正缓存
    }
}
