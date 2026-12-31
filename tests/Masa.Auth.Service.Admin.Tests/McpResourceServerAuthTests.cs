// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Duende.AspNetCore.Authentication.OAuth2Introspection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Mcp;
using Masa.Auth.Service.Admin.Mcp.Tools;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 纯 OAuth 标准的 MCP 资源服务器 SDK 契约锚定：
/// 零 Redis / 零 IConnectionMultiplexer 前提、无默认 RBAC 插件、AppId 非必填；
/// 撤销检查走标准 RFC 7662 内省（JWT 必须内省而不是因 SkipTokensWithDots 跳过），未配置内省时纯本地 JWT 验签。
/// </summary>
public class McpResourceServerAuthTests
{
    public sealed class StubIntrospectionHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public static int Calls;
        public static bool Succeed;
        public static Exception? ExceptionToThrow;

        public StubIntrospectionHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            Microsoft.Extensions.Logging.ILoggerFactory logger,
            System.Text.Encodings.Web.UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            Calls++;
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return Task.FromResult(Succeed
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "u-1") }, "introspection")), Scheme.Name))
                : AuthenticateResult.Fail("Token is inactive"));
        }
    }

    sealed class DummyRequirement : IAuthorizationRequirement { }

    sealed class DummyOtherHandler : AuthorizationHandler<DummyRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, DummyRequirement requirement) => Task.CompletedTask;
    }

    static ServiceCollection NewServices(Dictionary<string, string>? config = null, Action<MasaAuthMcpOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config ?? new Dictionary<string, string>()).Build());
        services.AddMasaAuthMcp(o =>
        {
            o.Resource = "https://biz.example.com/mcp";
            o.Authority = "https://sso.example.com/";
            // 传无 MCP 工具的基类库程序集（显式 ToolAssemblies，允许为空目录），避免扫描测试程序集里故意漏标 scope 的测试工具类
            o.ToolAssemblies.Add(typeof(string).Assembly);
            configure?.Invoke(o);
        });
        return services;
    }

    [Fact]
    public void Sdk_does_not_require_AppId_or_redis_and_registers_no_default_rbac_checker()
    {
        var services = NewServices();
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMcpToolPermissionChecker));
        Assert.DoesNotContain(services, d => d.ServiceType.FullName == "StackExchange.Redis.IConnectionMultiplexer");

        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IMcpToolPermissionChecker>());
        Assert.Equal("https://biz.example.com/mcp", provider.GetRequiredService<MasaAuthMcpOptions>().Resource);
        Assert.False(typeof(MasaAuthMcpOptions).GetProperties().Any(p => p.Name == "AppId"), "MasaAuthMcpOptions 不应暴露宿主 RBAC 专用的 AppId 属性");
    }

    [Fact]
    public async Task Authorization_handler_is_registered_even_with_preexisting_handlers_and_authorization_service()
    {
        // 模拟真实宿主：先 AddAuthorization()（框架注册 PassThroughAuthorizationHandler）并注册自定义 handler，再调 AddMasaAuthMcp
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        services.AddSingleton<IAuthorizationHandler, DummyOtherHandler>();
        services.AddMasaAuthMcp(o =>
        {
            o.Resource = "https://biz.example.com/mcp";
            o.Authority = "https://sso.example.com";
            o.ToolAssemblies.Add(typeof(UserAndRoleQueryTools).Assembly);
        });

        using var provider = services.BuildServiceProvider();
        var handlers = provider.GetServices<IAuthorizationHandler>().ToList();
        Assert.Single(handlers.OfType<McpResourceAccessAuthorizationHandler>());
        Assert.Contains(handlers, h => h is DummyOtherHandler);

        var catalog = provider.GetRequiredService<McpToolScopeCatalog>();
        Assert.Equal(3, catalog.AllScopes.Count);

        // 与 MapMasaAuthMcp 中完全一致的端点准入策略，走真实 IAuthorizationService 求值（原 P0：无 handler 导致带正确 scope 也 Forbidden）
        var policy = new AuthorizationPolicyBuilder(MasaAuthMcpSchemes.Policy)
            .RequireAuthenticatedUser()
            .AddRequirements(new McpResourceAccessRequirement(catalog.AllScopes))
            .Build();
        var authService = provider.GetRequiredService<IAuthorizationService>();

        ClaimsPrincipal UserWith(params string[] scopes)
        {
            var claims = new List<Claim> { new("sub", "user-1") };
            foreach (var s in scopes) claims.Add(new Claim("scope", s));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "mcp_jwt"));
        }

        var ok = await authService.AuthorizeAsync(UserWith(AuthMcpScopes.UserRead), policy);
        Assert.True(ok.Succeeded);

        var wrongScopeUser = UserWith("some.other.scope");
        var missing = await authService.AuthorizeAsync(wrongScopeUser, policy);
        Assert.False(missing.Succeeded);
        Assert.NotNull(missing.Failure);

        // 已认证但缺端点 scope：经 SDK 装饰器输出 403 + 绝对 PRM 地址（不带全量 scope 列表）
        var httpContext = new DefaultHttpContext { RequestServices = provider, User = wrongScopeUser };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("biz.example.com");
        httpContext.Response.Body = new MemoryStream();
        await provider.GetRequiredService<IAuthorizationMiddlewareResultHandler>()
            .HandleAsync(_ => Task.CompletedTask, httpContext, policy, PolicyAuthorizationResult.Forbid());

        Assert.Equal(StatusCodes.Status403Forbidden, httpContext.Response.StatusCode);
        var header = httpContext.Response.Headers["WWW-Authenticate"].ToString();
        Assert.Contains("error=\"insufficient_scope\"", header);
        Assert.Contains("resource_metadata=\"https://biz.example.com/.well-known/oauth-protected-resource\"", header);
        Assert.DoesNotContain("scope=\"", header);
    }

    [Fact]
    public void EntryAssembly_fallback_without_tools_fails_fast()
    {
        // 测试运行器的入口程序集（testhost / dotnet）没有任何 MCP 工具；ToolAssemblies 留空回退入口程序集时必须 fail-fast，不能静默启动成全 403
        var services = new ServiceCollection();
        var ex = Assert.Throws<InvalidOperationException>(() => services.AddMasaAuthMcp(o =>
        {
            o.Resource = "https://biz.example.com/mcp";
            o.Authority = "https://sso.example.com";
        }));
        Assert.Contains("ToolAssemblies", ex.Message);
    }

    [Fact]
    public void Options_validation_rejects_invalid_authority_resource_and_path()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMasaAuthMcp(o =>
        {
            o.Resource = "https://biz.example.com/mcp";
            o.Authority = "/";
        }));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMasaAuthMcp(o =>
        {
            o.Resource = "not-an-absolute-uri";
            o.Authority = "https://sso.example.com";
            o.ToolAssemblies.Add(typeof(UserAndRoleQueryTools).Assembly);
        }));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMasaAuthMcp(o =>
        {
            o.Resource = "https://biz.example.com/mcp";
            o.Authority = "https://sso.example.com";
            o.Path = "/mcp?x=1";
            o.ToolAssemblies.Add(typeof(UserAndRoleQueryTools).Assembly);
        }));
    }

    [Theory]
    [InlineData("", "https://sso.example.com")]
    [InlineData("https://biz.example.com/mcp", "")]
    public void Resource_and_authority_are_required(string resource, string authority)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMasaAuthMcp(o =>
        {
            o.Resource = resource;
            o.Authority = authority;
        }));
        Assert.NotNull(ex.Message);
    }

    [Fact]
    public void RequireHttpsMetadata_is_derived_from_authority_scheme()
    {
        using var httpsProvider = NewServices().BuildServiceProvider();
        var httpsJwt = httpsProvider.GetRequiredService<IOptionsFactory<JwtBearerOptions>>().Create(MasaAuthMcpSchemes.Jwt);
        var httpsIntrospection = httpsProvider.GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>().Create(MasaAuthMcpSchemes.Introspection);
        Assert.True(httpsJwt.RequireHttpsMetadata);
        Assert.True(httpsIntrospection.DiscoveryPolicy.RequireHttps);

        using var httpProvider = NewServices(configure: o => o.Authority = "http://localhost:18201").BuildServiceProvider();
        var httpJwt = httpProvider.GetRequiredService<IOptionsFactory<JwtBearerOptions>>().Create(MasaAuthMcpSchemes.Jwt);
        var httpIntrospection = httpProvider.GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>().Create(MasaAuthMcpSchemes.Introspection);
        Assert.False(httpJwt.RequireHttpsMetadata);
        Assert.False(httpIntrospection.DiscoveryPolicy.RequireHttps);
    }

    [Fact]
    public void Introspection_options_disable_skip_tokens_with_dots_for_jwt_and_merge_config()
    {
        var services = NewServices(new Dictionary<string, string>
        {
            ["IdentityServer:IntrospectionClientId"] = "biz-api-resource",
            ["IdentityServer:IntrospectionClientSecret"] = "secret-from-config",
            ["IdentityServer:IntrospectionCacheSeconds"] = "15"
        });

        using var provider = services.BuildServiceProvider();
        var introspection = provider.GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>()
            .Create(MasaAuthMcpSchemes.Introspection);

        Assert.False(introspection.SkipTokensWithDots);
        Assert.Equal("https://sso.example.com", introspection.Authority);
        Assert.Equal("biz-api-resource", introspection.ClientId);
        Assert.Equal("secret-from-config", introspection.ClientSecret);
        Assert.Equal(TimeSpan.FromSeconds(15), introspection.CacheDuration);

        // 显式 options 优先于配置键；CacheSeconds<=0 时禁用 HybridCache 两层写入
        var overrideServices = NewServices(
            new Dictionary<string, string> { ["IdentityServer:IntrospectionClientId"] = "from-config" },
            o =>
            {
                o.IntrospectionClientId = "from-options";
                o.IntrospectionClientSecret = "opt-secret";
                o.IntrospectionCacheSeconds = 0;
            });
        using var overrideProvider = overrideServices.BuildServiceProvider();
        var overridden = overrideProvider.GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>()
            .Create(MasaAuthMcpSchemes.Introspection);

        Assert.Equal("from-options", overridden.ClientId);
        Assert.Equal("opt-secret", overridden.ClientSecret);
        Assert.True(overridden.SetCacheEntryFlags.HasFlag(HybridCacheEntryFlags.DisableLocalCacheWrite));
    }

    [Fact]
    public void Introspection_cache_key_prefix_isolates_other_schemes_and_zero_cache_reads_random_prefix()
    {
        var factoryDisabled = NewServices().BuildServiceProvider()
            .GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>();
        var off1 = factoryDisabled.Create(MasaAuthMcpSchemes.Introspection);
        var off2 = factoryDisabled.Create(MasaAuthMcpSchemes.Introspection);

        Assert.StartsWith("mcp:off:", off1.CacheKeyPrefix);
        Assert.NotEqual(off1.CacheKeyPrefix, off2.CacheKeyPrefix);
        Assert.True(off1.SetCacheEntryFlags.HasFlag(HybridCacheEntryFlags.DisableLocalCacheWrite));

        using var enabledProvider = NewServices(configure: o =>
        {
            o.IntrospectionClientId = "id";
            o.IntrospectionClientSecret = "secret";
            o.IntrospectionCacheSeconds = 10;
        }).BuildServiceProvider();
        var on = enabledProvider.GetRequiredService<IOptionsFactory<OAuth2IntrospectionOptions>>()
            .Create(MasaAuthMcpSchemes.Introspection);
        Assert.Equal("mcp:", on.CacheKeyPrefix);
        Assert.Equal(TimeSpan.FromSeconds(10), on.CacheDuration);
        Assert.False(on.SetCacheEntryFlags.HasFlag(HybridCacheEntryFlags.DisableLocalCacheWrite));
    }

    [Fact]
    public void Shared_backchannel_http_client_timeout_is_only_overridden_when_mcp_introspection_enabled()
    {
        TimeSpan ResolveTimeout(IServiceProvider provider)
        {
            var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
                .Get(OAuth2IntrospectionDefaults.BackChannelHttpClientName);
            using var client = new HttpClient();
            foreach (var configure in options.HttpClientActions) configure(client);
            return client.Timeout;
        }

        // 未启用 MCP 内省：默认 100s 超时保持不变，不覆盖宿主其它内省 client
        using var disabledProvider = NewServices().BuildServiceProvider();
        Assert.Equal(TimeSpan.FromSeconds(100), ResolveTimeout(disabledProvider));

        using var enabledProvider = NewServices(configure: o =>
        {
            o.IntrospectionClientId = "id";
            o.IntrospectionClientSecret = "secret";
        }).BuildServiceProvider();
        Assert.Equal(TimeSpan.FromSeconds(10), ResolveTimeout(enabledProvider));
    }

    static async Task<TokenValidatedContext> RunTokenValidatedAsync(ServiceCollection services, bool withPrincipal = true, CancellationToken requestAborted = default)
    {
        using var provider = services.BuildServiceProvider();
        var jwt = provider.GetRequiredService<IOptionsFactory<JwtBearerOptions>>().Create(MasaAuthMcpSchemes.Jwt);
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        httpContext.Request.Headers.Authorization = "Bearer header.payload.signature";
        if (requestAborted.CanBeCanceled) httpContext.RequestAborted = requestAborted;
        var scheme = new AuthenticationScheme(MasaAuthMcpSchemes.Jwt, MasaAuthMcpSchemes.Jwt, typeof(JwtBearerHandler));
        var context = new TokenValidatedContext(httpContext, scheme, jwt)
        {
            Principal = withPrincipal ? new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "u-1") }, "test")) : null
        };

        await jwt.Events.OnTokenValidated(context);
        return context;
    }

    static void ReplaceIntrospectionWithStub(ServiceCollection services)
    {
        services.Configure<AuthenticationOptions>(o =>
        {
            o.Schemes.Single(s => s.Name == MasaAuthMcpSchemes.Introspection).HandlerType = typeof(StubIntrospectionHandler);
        });
    }

    [Fact]
    public async Task Without_introspection_credentials_token_validated_passes_locally_without_calling_introspection()
    {
        StubIntrospectionHandler.Calls = 0;
        StubIntrospectionHandler.ExceptionToThrow = null;
        var services = NewServices();
        ReplaceIntrospectionWithStub(services);

        var context = await RunTokenValidatedAsync(services);

        Assert.Null(context.Result);
        Assert.Equal(0, StubIntrospectionHandler.Calls);
    }

    [Fact]
    public async Task With_introspection_credentials_active_token_passes_and_inactive_or_missing_principal_fails()
    {
        var services = NewServices(configure: o =>
        {
            o.IntrospectionClientId = "biz-api";
            o.IntrospectionClientSecret = "secret";
        });
        ReplaceIntrospectionWithStub(services);

        StubIntrospectionHandler.Calls = 0;
        StubIntrospectionHandler.Succeed = true;
        StubIntrospectionHandler.ExceptionToThrow = null;
        var active = await RunTokenValidatedAsync(services);
        Assert.Null(active.Result);
        Assert.Equal(1, StubIntrospectionHandler.Calls);

        StubIntrospectionHandler.Succeed = false;
        var inactive = await RunTokenValidatedAsync(services);
        Assert.NotNull(inactive.Result?.Failure);

        var missingPrincipal = await RunTokenValidatedAsync(services, withPrincipal: false);
        Assert.NotNull(missingPrincipal.Result?.Failure);
        StubIntrospectionHandler.ExceptionToThrow = null;
    }

    [Fact]
    public async Task Introspection_timeout_or_network_or_discovery_exception_yields_fail_not_unhandled_exception()
    {
        foreach (var exception in new Exception[] { new TaskCanceledException(), new InvalidOperationException(), new HttpRequestException() })
        {
            var services = NewServices(configure: o =>
            {
                o.IntrospectionClientId = "biz-api";
                o.IntrospectionClientSecret = "secret";
            });
            ReplaceIntrospectionWithStub(services);
            StubIntrospectionHandler.ExceptionToThrow = exception;
            try
            {
                // JwtBearer 对 OnTokenValidated 抛出的异常会原样重抛成 500；SDK 必须自行捕获并 ctx.Fail（上层表现为 401）
                var context = await RunTokenValidatedAsync(services);
                Assert.NotNull(context.Result?.Failure);
            }
            finally
            {
                StubIntrospectionHandler.ExceptionToThrow = null;
            }
        }
    }

    [Fact]
    public async Task Introspection_caller_request_aborted_cancellation_is_not_swallowed()
    {
        var services = NewServices(configure: o =>
        {
            o.IntrospectionClientId = "biz-api";
            o.IntrospectionClientSecret = "secret";
        });
        ReplaceIntrospectionWithStub(services);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        StubIntrospectionHandler.ExceptionToThrow = new OperationCanceledException("client disconnected", cts.Token);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunTokenValidatedAsync(services, requestAborted: cts.Token));
        }
        finally
        {
            StubIntrospectionHandler.ExceptionToThrow = null;
        }
    }

    static X509Certificate2 CreateSelfSignedCertificate(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=mcp-test-selfsigned", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    static X509Certificate2 CreateNonSelfSignedCertificate()
    {
        using var rootRsa = RSA.Create(2048);
        var rootReq = new CertificateRequest("CN=mcp-test-ca", rootRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using var ca = rootReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));

        using var childRsa = RSA.Create(2048);
        var childReq = new CertificateRequest("CN=mcp-test-child", childRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return childReq.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), Guid.NewGuid().ToByteArray());
    }

    [Fact]
    public void Self_signed_certificate_exception_requires_valid_period_and_self_issuer()
    {
        using var validSelfSigned = CreateSelfSignedCertificate(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var expiredSelfSigned = CreateSelfSignedCertificate(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-5));
        using var notYetValidSelfSigned = CreateSelfSignedCertificate(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(10));
        using var nonSelfSigned = CreateNonSelfSignedCertificate();

        Assert.NotEqual(nonSelfSigned.Subject, nonSelfSigned.Issuer);

        // 链正常直接放行
        Assert.True(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, validSelfSigned, null, SslPolicyErrors.None));
        // 链不受信时，自签但过期/未生效或非自签一律拒绝
        Assert.True(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, validSelfSigned, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, expiredSelfSigned, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, notYetValidSelfSigned, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, nonSelfSigned, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(MasaAuthMcpExtensions.AcceptIntranetCertificate(null, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }
}
