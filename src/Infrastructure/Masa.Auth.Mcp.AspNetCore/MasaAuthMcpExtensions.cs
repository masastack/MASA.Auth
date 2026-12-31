// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Duende.AspNetCore.Authentication.OAuth2Introspection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// MCP 资源服务器鉴权基建的一行接入扩展（纯 OAuth 2.1 / MCP 标准包，零其它 Auth 项目依赖）：
/// 封装严格 aud 的 JWT 验签（<c>mcp_jwt</c>）、401 带绝对 <c>resource_metadata</c> 的 MCP challenge、PRM 文档、
/// 工具级 scope step-up（403 <c>insufficient_scope</c>）与结构化工具审计。
/// <para>前置条件：宿主需自行调用 <c>AddAuthorization()</c>、<c>UseAuthentication()</c>、<c>UseAuthorization()</c>，并通过
/// <c>AddMcpServer().WithHttpTransport()</c> 注册 MCP Server 与工具；本 SDK 只对 <c>tools/call</c> 提供工具级 scope/RBAC 保护，不保护 Resources/Prompts。</para>
/// <para>令牌撤销：配置了 Introspection 客户端凭据（<see cref="MasaAuthMcpOptions.IntrospectionClientId"/> / Secret 或进程根配置键
/// <c>IdentityServer:IntrospectionClientId</c> / <c>IntrospectionClientSecret</c>）时，本地验签后调 SSO 标准 <c>/connect/introspect</c>
/// （由 SSO <c>IsActiveAsync</c> 钩子统一判踢人/Agent 水位线，内省异常/超时/不可达 fail-closed 401）；未配置则纯本地 JWT 验签，撤销随短 TTL 自然生效。</para>
/// <para>主体 RBAC：SDK 不内置默认实现。宿主向 DI 注册 <see cref="IMcpToolPermissionChecker"/> 才在 scope 通过后追加 RBAC 判定。</para>
/// <para>普通业务 API 如需隔离 MCP/Agent 令牌，可在普通 Bearer 校验的 <c>OnTokenValidated</c> 中调用
/// <see cref="McpAuthResponses.IsMcpRestrictedToken"/> 拒绝带本 MCP <c>aud</c> 或 <c>agent_id</c> 的令牌。</para>
/// </summary>
public static class MasaAuthMcpExtensions
{
    const string IntrospectionClientIdConfigKey = "IdentityServer:IntrospectionClientId";
    const string IntrospectionClientSecretConfigKey = "IdentityServer:IntrospectionClientSecret";
    const string IntrospectionCacheSecondsConfigKey = "IdentityServer:IntrospectionCacheSeconds";
    const string IntrospectionLoggerCategory = "Masa.Auth.Mcp.Introspection";

    static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
    static readonly TimeSpan IntrospectionBackchannelTimeout = TimeSpan.FromSeconds(10);

    /// <summary>注册 MCP 资源服务器的认证、PRM、目录与授权结果装饰器。若自定义了 <c>IAuthorizationMiddlewareResultHandler</c>，请在调用本方法前注册。</summary>
    public static IServiceCollection AddMasaAuthMcp(this IServiceCollection services, Action<MasaAuthMcpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new MasaAuthMcpOptions();
        configure(options);
        var usedEntryAssemblyFallback = NormalizeAndValidate(options);

        var catalog = new McpToolScopeCatalog(options.ToolAssemblies);
        if (usedEntryAssemblyFallback && catalog.AllScopes.Count == 0)
        {
            throw new InvalidOperationException(
                "MasaAuthMcpOptions.ToolAssemblies 未配置，回退扫描入口程序集但未发现任何带 [McpToolScope] 的 [McpServerTool] public 工具方法；请显式配置 ToolAssemblies。");
        }

        var resourceMetadata = new ProtectedResourceMetadata
        {
            Resource = options.Resource,
            AuthorizationServers = new List<string> { options.Authority },
            ScopesSupported = catalog.AllScopes.ToList(),
            ResourceName = options.DisplayName
        };

        // Authority 为 https 时强制 HTTPS 发现元数据（自签证书由证书回调豁免），仅当显式配置 http 开发地址时允许 HTTP；无需额外开关
        var requireHttpsMetadata = options.Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        services.AddSingleton(options);
        services.AddSingleton(catalog);
        services.AddSingleton(resourceMetadata);
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.TryAddSingleton(sp =>
        {
            var settings = McpIntrospectionSettings.Create(sp.GetService<IConfiguration>(), sp.GetRequiredService<MasaAuthMcpOptions>());
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger(IntrospectionLoggerCategory);
            if (settings.Enabled)
                logger?.LogInformation("MCP token revocation checks use SSO introspection at {Authority} (cacheSeconds={CacheSeconds})", options.Authority, settings.CacheSeconds);
            else
                logger?.LogWarning("MCP introspection is not configured (IntrospectionClientId/Secret or IdentityServer:Introspection*); tokens are only validated locally and revocation takes effect when the token expires");
            return settings;
        });

        // 必须 TryAddEnumerable（按实现类型去重）：TryAddSingleton 会在框架默认 PassThroughAuthorizationHandler 或宿主自定义 handler 已存在时整体跳过本 handler
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, McpResourceAccessAuthorizationHandler>());

        var builder = services.AddAuthentication();
        builder.AddJwtBearer(MasaAuthMcpSchemes.Jwt, jwt =>
        {
            jwt.Authority = options.Authority;
            jwt.RequireHttpsMetadata = requireHttpsMetadata;
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.ValidateIssuer = true;
            jwt.TokenValidationParameters.ValidIssuer = options.Authority;
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidAudience = options.Resource;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.ClockSkew = ClockSkew;
            jwt.BackchannelHttpHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = AcceptIntranetCertificate
            };
            jwt.Events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    if (ctx.Principal == null)
                    {
                        ctx.Fail("Token principal is missing");
                        return;
                    }

                    var settings = ctx.HttpContext.RequestServices.GetRequiredService<McpIntrospectionSettings>();
                    if (!settings.Enabled) return;

                    // 标准 RFC 7662 内省：SSO IsActiveAsync 已覆盖人类踢人与 Agent revoked-at 水位线；
                    // 内省 active=false、超时或发现/网络异常一律拒绝并走 401（fail-closed）。JwtBearer 对 OnTokenValidated 抛出的异常会原样重抛成 500，故在此捕获。
                    try
                    {
                        var introspection = await ctx.HttpContext.AuthenticateAsync(MasaAuthMcpSchemes.Introspection);
                        if (!introspection.Succeeded)
                        {
                            ctx.Fail("Access token is revoked or failed introspection");
                        }
                    }
                    catch (OperationCanceledException) when (ctx.HttpContext.RequestAborted.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var logger = ctx.HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(IntrospectionLoggerCategory);
                        logger?.LogWarning(ex, "MCP token introspection threw; failing token validation with 401 (fail-closed)");
                        ctx.Fail("Access token introspection failed");
                    }
                }
            };
        })
        .AddOAuth2Introspection(MasaAuthMcpSchemes.Introspection, _ => { })
        .AddMcp(mcp =>
        {
            mcp.ResourceMetadata = resourceMetadata;
            mcp.ResourceMetadataUri = new Uri(McpAuthResponses.ResourceMetadataPath, UriKind.Relative);
        })
        .AddPolicyScheme(MasaAuthMcpSchemes.Policy, "MCP OAuth 2.1", policy =>
        {
            policy.ForwardAuthenticate = MasaAuthMcpSchemes.Jwt;
            policy.ForwardChallenge = McpAuthenticationDefaults.AuthenticationScheme;
        });

        // Duende OAuth2Introspection 选项从合并后的内省配置填充；JWT 带 '.'，必须显式关闭 SkipTokensWithDots（默认 true 会跳过 JWT 不内省）
        services.AddOptions<OAuth2IntrospectionOptions>(MasaAuthMcpSchemes.Introspection)
            .Configure<McpIntrospectionSettings>((introspection, settings) =>
            {
                introspection.Authority = options.Authority;
                introspection.ClientId = settings.ClientId;
                introspection.ClientSecret = settings.ClientSecret;
                introspection.SkipTokensWithDots = false;
                introspection.DiscoveryPolicy.RequireHttps = requireHttpsMetadata;

                // Duende 内省默认共享同一 HybridCache 且只按 token 哈希做键、读取时只禁写不禁读：
                // CacheSeconds<=0 使用进程级随机前缀且禁写，确保任何旧缓存/其它 scheme 缓存都不会被读到；
                // CacheSeconds>0 使用固定 mcp: 前缀并设 CacheDuration，与宿主其它内省 scheme 互不污染。
                if (settings.CacheSeconds <= 0)
                {
                    introspection.CacheKeyPrefix = $"mcp:off:{Guid.NewGuid():N}:";
                    introspection.SetCacheEntryFlags = HybridCacheEntryFlags.DisableLocalCacheWrite
                                                      | HybridCacheEntryFlags.DisableDistributedCacheWrite;
                }
                else
                {
                    introspection.CacheKeyPrefix = "mcp:";
                    introspection.CacheDuration = TimeSpan.FromSeconds(settings.CacheSeconds);
                }
            });

        // Duende 所有内省 scheme 硬编码共用同一个 BackChannelHttpClient；仅在 MCP 内省启用时追加超时与自签证书策略，未启用时绝不修改全局共享 client
        services.AddHttpClient(OAuth2IntrospectionDefaults.BackChannelHttpClientName)
            .ConfigureHttpClient((sp, client) =>
            {
                if (sp.GetRequiredService<McpIntrospectionSettings>().Enabled)
                    client.Timeout = IntrospectionBackchannelTimeout;
            })
            .UseSocketsHttpHandler((handler, sp) =>
            {
                if (sp.GetRequiredService<McpIntrospectionSettings>().Enabled)
                    handler.SslOptions.RemoteCertificateValidationCallback = AcceptIntranetCertificate;
            });

        DecorateAuthorizationResultHandler(services);
        return services;
    }

    /// <summary>在 <c>UseAuthorization()</c> 之后调用，挂载工具级 scope/RBAC 前置中间件。</summary>
    public static IApplicationBuilder UseMasaAuthMcp(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<McpToolAuthorizationMiddleware>();
    }

    /// <summary>
    /// 映射 MCP HTTP 端点（带 scope 准入策略）与匿名 PRM 端点。
    /// 根路径 PRM 由 MCP SDK 的 <c>McpAuthenticationHandler</c> 在 <c>UseAuthentication()</c> 阶段直接响应（需在宿主正常调用 <c>UseAuthentication</c>）；
    /// 这里额外映射带资源路径后缀的 PRM（如 <c>/.well-known/oauth-protected-resource/mcp</c>）。
    /// </summary>
    public static IEndpointConventionBuilder MapMasaAuthMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = endpoints.ServiceProvider.GetRequiredService<MasaAuthMcpOptions>();
        var metadata = endpoints.ServiceProvider.GetRequiredService<ProtectedResourceMetadata>();
        var catalog = endpoints.ServiceProvider.GetRequiredService<McpToolScopeCatalog>();

        endpoints.MapGet(McpAuthResponses.ResourceMetadataPath + options.Path,
                () => Results.Json(metadata, McpJsonUtilities.DefaultOptions))
            .AllowAnonymous();

        var policy = new AuthorizationPolicyBuilder(MasaAuthMcpSchemes.Policy)
            .RequireAuthenticatedUser()
            .AddRequirements(new McpResourceAccessRequirement(catalog.AllScopes))
            .Build();

        return endpoints.MapMcp(options.Path).RequireAuthorization(policy);
    }

    // 内网自签证书豁免：链正常放行；否则仅放行仍在有效期内的自签证书（过期/未生效/非自签一律拒绝）
    internal static bool AcceptIntranetCertificate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None) return true;
        if (certificate == null || !string.Equals(certificate.Subject, certificate.Issuer, StringComparison.Ordinal)) return false;

        using var owned = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var cert2 = (X509Certificate2?)certificate ?? owned!;
        var now = DateTime.Now;
        return cert2.NotBefore <= now && now <= cert2.NotAfter;
    }

    static bool NormalizeAndValidate(MasaAuthMcpOptions options)
    {
        options.Authority = options.Authority?.Trim().TrimEnd('/') ?? "";
        if (!Uri.TryCreate(options.Authority, UriKind.Absolute, out var authorityUri) ||
            (authorityUri.Scheme != Uri.UriSchemeHttp && authorityUri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(authorityUri.Host))
            throw new InvalidOperationException("MasaAuthMcpOptions.Authority 必须是非空的绝对 http(s) URI（SSO 地址）。");

        if (string.IsNullOrWhiteSpace(options.Resource) ||
            !Uri.TryCreate(options.Resource, UriKind.Absolute, out var resourceUri) ||
            !string.IsNullOrEmpty(resourceUri.Fragment))
            throw new InvalidOperationException("MasaAuthMcpOptions.Resource 必须是不带片段的绝对 URI（MCP canonical URI / JWT aud）。");

        if (string.IsNullOrWhiteSpace(options.Path) || !options.Path.StartsWith('/') || options.Path == "/" ||
            options.Path.EndsWith('/') || options.Path.Contains('?') || options.Path.Contains('#'))
            throw new InvalidOperationException("MasaAuthMcpOptions.Path 必须是以 '/' 开头的非根路径，且不含尾斜杠、查询串或片段（如 /mcp）。");

        if (options.ToolAssemblies.Any(a => a == null))
            throw new InvalidOperationException("MasaAuthMcpOptions.ToolAssemblies 不能包含 null 元素。");

        options.DisplayName = string.IsNullOrWhiteSpace(options.DisplayName) ? options.Resource : options.DisplayName;

        var usedEntryAssemblyFallback = options.ToolAssemblies.Count == 0;
        if (usedEntryAssemblyFallback && Assembly.GetEntryAssembly() != null)
        {
            options.ToolAssemblies.Add(Assembly.GetEntryAssembly()!);
        }

        return usedEntryAssemblyFallback;
    }

    static void DecorateAuthorizationResultHandler(IServiceCollection services)
    {
        var existing = services.LastOrDefault(d => d.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
        if (existing != null) services.Remove(existing);

        services.Add(new ServiceDescriptor(typeof(IAuthorizationMiddlewareResultHandler), sp =>
        {
            var inner = ResolveInnerResultHandler(sp, existing);
            return new McpAuthorizationMiddlewareResultHandler(inner);
        }, existing?.Lifetime ?? ServiceLifetime.Scoped));
    }

    static IAuthorizationMiddlewareResultHandler ResolveInnerResultHandler(IServiceProvider sp, ServiceDescriptor? descriptor)
    {
        if (descriptor == null) return new AuthorizationMiddlewareResultHandler();
        if (descriptor.ImplementationInstance is IAuthorizationMiddlewareResultHandler instance) return instance;
        if (descriptor.ImplementationFactory != null)
            return (IAuthorizationMiddlewareResultHandler)descriptor.ImplementationFactory(sp)!;
        return (IAuthorizationMiddlewareResultHandler)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
    }

    internal sealed record McpIntrospectionSettings(string? ClientId, string? ClientSecret, int CacheSeconds)
    {
        public bool Enabled => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

        public static McpIntrospectionSettings Create(IConfiguration? configuration, MasaAuthMcpOptions options)
        {
            var clientId = string.IsNullOrWhiteSpace(options.IntrospectionClientId)
                ? configuration?[IntrospectionClientIdConfigKey]
                : options.IntrospectionClientId;
            var clientSecret = string.IsNullOrWhiteSpace(options.IntrospectionClientSecret)
                ? configuration?[IntrospectionClientSecretConfigKey]
                : options.IntrospectionClientSecret;

            int cacheSeconds;
            if (options.IntrospectionCacheSeconds.HasValue)
                cacheSeconds = options.IntrospectionCacheSeconds.Value;
            else if (!int.TryParse(configuration?[IntrospectionCacheSecondsConfigKey], out cacheSeconds))
                cacheSeconds = 0;

            return new McpIntrospectionSettings(clientId, clientSecret, cacheSeconds);
        }
    }
}
