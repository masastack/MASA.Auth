// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using MASA.Lingua.SDK.AspNetCore;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure;
using Masa.Auth.Web.Sso.Infrastructure.BackgroundJobs;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Contrib.Configuration.ConfigurationApi.Dcc;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Masa.BuildingBlocks.Globalization.I18n;
using Microsoft.Extensions.Http;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAutoInject();

await builder.Services.AddMasaStackConfigAsync(MasaStackProject.Auth, MasaStackApp.SSO);
var masaStackConfig = builder.Services.GetMasaStackConfig();

// Add services to the container.
builder.Services.AddSingleton<EnvironmentDataService>();
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddMasaBlazor(builder =>
{
    builder.ConfigureTheme(theme =>
    {
        theme.Dark = false;
        theme.Themes.Light.Primary = "#4318FF";
        theme.Themes.Light.Accent = "#4318FF";
    });
}).AddI18nForServer("wwwroot/i18n");
builder.Services.AddHttpContextAccessor();
builder.Services.AddHealthChecks();
builder.Services.AddMasaIdentity();

// i18n 接口链：用于 connect/token 等非 Blazor 管线的多语言报错（资源覆盖登录端点 validator 的硬编码消息）。
// 词条来源改为 Lingua 平台（热更新），本地 Assets/I18n JSON 即离线兜底（Lingua 同步的最新版本也会落盘到同一位置）。
builder.Services.AddLinguaMasaI18n(options =>
{
    //ProjectCode 按 MASA_STACK 推导(sso.id,如 auth-sso-staging),离线目录固定;
    //环境差异配置与 WriteKey 走 DCC(唯一密钥来源,不入仓库)
    options.ProjectCode = masaStackConfig.GetId(MasaStackProject.Auth, MasaStackApp.SSO);
    options.LocalJsonDirectory = "Assets/I18n";
    builder.Services.GetMasaConfiguration().ConfigurationApi.GetDefault().GetSection("Lingua").Bind(options);
});

// i18n UI 链：登录页 Blazor 词条（T("Login") 等）也由 Lingua 供词。检测到 AddLinguaMasaI18n 注册的共享
// store 后自动进入订阅模式：与接口报错共用同一条 SSE/轮询同步链，平台发布后新 circuit 秒级生效；
// wwwroot/i18n 静态 JSON 保留作离线兜底，Lingua 不可达时 UI 照常显示。
builder.Services.AddLinguaForMasaBlazor(options =>
{
    //与 AddLinguaMasaI18n 同口径:ProjectCode 代码推导 + DCC 环境配置
    options.ProjectCode = masaStackConfig.GetId(MasaStackProject.Auth, MasaStackApp.SSO);
    options.LocalJsonDirectory = "Assets/I18n";
    builder.Services.GetMasaConfiguration().ConfigurationApi.GetDefault().GetSection("Lingua").Bind(options);
});

// 多语言诊断（SDK 内置）：状态快照 + 启动结论日志，不依赖业务代码；端点由 MapLinguaStatus 暴露
builder.Services.AddLinguaDiagnostics();

#if DEBUG
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAllOrigins", policy =>
    {
        policy.AllowAnyOrigin()
        .AllowAnyHeader()
        .AllowAnyMethod();
    });
});
#endif
StackExchangeRedisInstrumentation redisInstrumentation = default!;
var authDomain = masaStackConfig.GetAuthServiceDomain();

#if DEBUG
authDomain = "http://localhost:18002";
#endif

//tsc
builder.Services.AddObservable(builder.Logging, new MasaObservableOptions
{
    ServiceNameSpace = builder.Environment.EnvironmentName,
    ServiceVersion = masaStackConfig.Version,
    ServiceName = masaStackConfig.GetId(MasaStackProject.Auth, MasaStackApp.SSO),
    Layer = masaStackConfig.Namespace,
    ServiceInstanceId = builder.Configuration.GetValue<string>("HOSTNAME")!
}, masaStackConfig.OtlpUrl, true
, traceInstrumentConfig: traceBuilder =>
{
    traceBuilder.AddRedisInstrumentation(options =>
            {
                options.SetVerboseDatabaseStatements = true;
            })
            .ConfigureRedisInstrumentation(instrumentation =>
            {
                redisInstrumentation = instrumentation;
            });
});


var redisOption = new RedisConfigurationOptions
{
    Servers = new List<RedisServerOptions> {
        new RedisServerOptions()
        {
            Host= masaStackConfig.RedisModel.RedisHost,
            Port= masaStackConfig.RedisModel.RedisPort
        }
    },
    DefaultDatabase = masaStackConfig.RedisModel.RedisDb,
    Password = masaStackConfig.RedisModel.RedisPassword
};

builder.Services.AddAuthClient(authDomain, redisOption, connectConfig: connect => redisInstrumentation.AddConnection(connect));
// 将入站请求的语言信息（Accept-Language / ?culture= / 语言 Cookie）透传给 Auth 服务，
// 使 connect/token 流程中 Auth 返回的 UserFriendlyException 报错文案按请求语言本地化
builder.Services.Configure<HttpClientFactoryOptions>(Masa.Contrib.StackSdks.Auth.Constants.DEFAULT_CLIENT_NAME, options =>
{
    options.HttpMessageHandlerBuilderActions.Add(hb =>
        hb.AdditionalHandlers.Add(new CultureForwardingHandler(
            hb.Services.GetRequiredService<IHttpContextAccessor>())));
});
builder.Services.AddMcClient(masaStackConfig.GetMcServiceDomain());
builder.Services.AddPmClient(masaStackConfig.GetPmServiceDomain());
builder.Services.AddTransient<IConsentMessageStore, ConsentResponseStore>();
// 门户 Cookie 寿命、"记住我"时长、门户会话行 Expiration、登出时 sid 水位线 TTL 都是同一个常量：
// OnlineUserConsts.SsoCookieMaxLifetime（Admin 算踢人水位线 TTL 的下限也取它，两个进程共用一份代码，不需要配成一致）。
builder.Services.AddScoped<IEventSink, IdentityServerEventSink>();
builder.Services.AddSameSiteCookiePolicy();
builder.Services.AddMultilevelCache(distributedCacheOptions =>
{
    distributedCacheOptions.UseStackExchangeRedisCache(redisOption, connectConfig: connect => redisInstrumentation.AddConnection(connect));
});
builder.Services.AddScoped<CookieStorage>();

var connectionString = masaStackConfig.GetConnectionString(MasaStackProject.Auth.Name);

builder.Services.AddDbContext<PersistedGrantDbContext>(options =>
{
    options.UseNpgsql(connectionString);
});

var identityServerBuilder = builder.Services.AddOidcCacheStorage(redisOption)
    .AddIdentityServer(options =>
    {
        options.UserInteraction.ErrorUrl = "/error/500";
        options.Events.RaiseSuccessEvents = true;
        // 支持 CIMD URL 型 client_id（DB 列 nvarchar(200)，IS4 4.1.2 默认上限 100）
        options.InputLengthRestrictions.ClientId = 200;
        // 固定外部 issuer（RFC 8707 aud / RFC 9207 iss 稳定性要求）：显式配置优先，缺省回退到与 Admin 同源的 GetSsoDomain()
        var configuredIssuer = builder.Configuration["IdentityServer:IssuerUri"];
        options.IssuerUri = (string.IsNullOrWhiteSpace(configuredIssuer) ? masaStackConfig.GetSsoDomain() : configuredIssuer).TrimEnd('/');
    })
    .AddOperationalStore<PersistedGrantDbContext>(options =>
    {
        var migrationsAssembly = typeof(PersistedGrantDbContext).Assembly.GetName().Name;
        options.ConfigureDbContext = builder =>
            builder.UseNpgsql(connectionString, sql => sql.MigrationsAssembly(migrationsAssembly));

        options.EnableTokenCleanup = true;
        // IS4 默认表名是复数形式，覆盖为与 AuthDbContext 一致的 auth schema 单数表名
        options.PersistedGrants = new TableConfiguration("PersistedGrant", "auth");
        options.DeviceFlowCodes = new TableConfiguration("DeviceFlowCodes", "auth");
    })
    .AddClientStore<MasaClientStore>()
    .AddResourceStore<MasaResourceStore>()
    .AddResourceOwnerValidator<ResourceOwnerPasswordValidator>()
    .AddProfileService<UserProfileService>()
    .AddCustomTokenRequestValidator<CustomTokenRequestValidator>()
    .AddCustomAuthorizeRequestValidator<Masa.Auth.Web.Sso.Infrastructure.Mcp.McpAuthorizeRequestValidator>()
    .AddRedirectUriValidator<Masa.Auth.Web.Sso.Infrastructure.Mcp.McpRedirectUriValidator>()
    .AddAuthorizeInteractionResponseGenerator<Masa.Auth.Web.Sso.Infrastructure.OnlineUser.ClientSessionInteraction>()
    .AddExtensionGrantValidator<PhoneCodeGrantValidator>()
    .AddExtensionGrantValidator<EmailCodeGrantValidator>()
    .AddExtensionGrantValidator<LocalPhoneNumberGrantValidator>()
    .AddExtensionGrantValidator<ThirdPartyIdpGrantValidator>()
    .AddExtensionGrantValidator<LdapGrantValidator>()
    // 旧版 grant_type=impersonation（已过时）
#pragma warning disable CS0618
    .AddExtensionGrantValidator<ImpersonationGrantValidator>()
#pragma warning restore CS0618
    // RFC 7523 JWT Bearer 域身份断言
    .AddExtensionGrantValidator<JwtBearerAssertionGrantValidator>()
    // RFC 8693 token exchange 模拟登录
    .AddExtensionGrantValidator<TokenExchangeGrantValidator>()
    //踢人通知在后台服务（无 HttpContext）里发送：IS4 默认实现会因取不到 HttpContext 抛异常，
    //这里替换为可显式指定 issuer 的实现；有 HttpContext 的请求内场景行为不变
    .AddBackChannelLogoutService<KickBackChannelLogoutService>();

// IdentityModel 8.x 会把 JSON claim（如 act）写成嵌套数组，须在 token 生成后修正
builder.Services.Replace(ServiceDescriptor.Transient<ITokenCreationService, JsonClaimTokenCreationService>());
builder.Services.Replace(ServiceDescriptor.Transient<IRefreshTokenService, Masa.Auth.Web.Sso.Infrastructure.OnlineUser.DeviceLabelRefreshTokenService>());

// ==================== Agent 与 MCP OAuth 2.1 扩展注册（在 AddIdentityServer 链之后统一覆盖接口实现） ====================
builder.Services.AddMemoryCache();
builder.Services.AddTransient<Masa.Auth.Web.Sso.Infrastructure.Stores.MasaClientStore>();
builder.Services.AddTransient<Masa.Auth.Web.Sso.Infrastructure.Cimd.CimDClientStore>();
builder.Services.Replace(ServiceDescriptor.Transient<IClientStore, Masa.Auth.Web.Sso.Infrastructure.Agents.AgentMcpClientStore>());

builder.Services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Cimd.CimDMetadataFetcher>();
builder.Services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Cimd.ICimDOutboundRateLimiter, Masa.Auth.Web.Sso.Infrastructure.Cimd.CimDOutboundRateLimiter>();
builder.Services.AddScoped<Masa.Auth.Web.Sso.Infrastructure.Cimd.CimDMetadataResolver>();

builder.Services.AddScoped<Masa.Auth.Web.Sso.Infrastructure.Agents.IAgentCatalogClient, Masa.Auth.Web.Sso.Infrastructure.Agents.AgentCatalogClient>();
builder.Services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Mcp.IMcpResourceCatalog, Masa.Auth.Web.Sso.Infrastructure.Mcp.McpResourceCatalog>();
builder.Services.AddScoped<Masa.Auth.Web.Sso.Infrastructure.Agents.AgentOBOExchangeSupport>();
builder.Services.TryAddTransient<IdentityServer4.Validation.StrictRedirectUriValidator>();

// 使用 IS4 公共具体实现作为内层，再替换接口包装（避免自注入循环）
builder.Services.TryAddTransient<IdentityServer4.ResponseHandling.DiscoveryResponseGenerator>();
builder.Services.Replace(ServiceDescriptor.Transient<IdentityServer4.ResponseHandling.IDiscoveryResponseGenerator, Masa.Auth.Web.Sso.Infrastructure.Mcp.McpDiscoveryResponseGenerator>());

builder.Services.TryAddTransient<IdentityServer4.Validation.DefaultResourceValidator>();
builder.Services.Replace(ServiceDescriptor.Transient<IResourceValidator, Masa.Auth.Web.Sso.Infrastructure.Mcp.McpResourceValidator>());

// RFC 7009 /connect/revocation 使用 IS4 原生实现（只撤销 refresh / reference token）。
// 不实现 JWT 单 token 黑名单：MCP/Agent JWT 依赖分钟级短 TTL + 用户踢人水位线 + Agent 撤销水位线熔断。

if (builder.Environment.IsDevelopment())
{
    identityServerBuilder.AddDeveloperSigningCredential();
}
else
{
    var serverCertificate = X509Certificate2.CreateFromPemFile("./ssl/tls.crt", "./ssl/tls.key");
    builder.WebHost.UseKestrel(option =>
    {
        option.ConfigureHttpsDefaults(options =>
        {
            options.ServerCertificate = serverCertificate;
            options.CheckCertificateRevocation = false;
        });
    });
    identityServerBuilder.AddSigningCredential(serverCertificate);
}


var protectionConnect = ConnectionMultiplexer.Connect((ConfigurationOptions)redisOption);
redisInstrumentation.AddConnection(protectionConnect);
builder.Services.AddSingleton<IConnectionMultiplexer>(protectionConnect);
builder.Services.AddDataProtection()
    .PersistKeysToStackExchangeRedis(protectionConnect);

builder.Services.AddHotUpdateAuthenticationExternal<AuthenticationExternalHandler, RemoteAuthenticationDefaultsProvider>();

builder.Services.AddScoped<IUserSession, ClientUserSession>();

//踢人通知消费：Admin 删 grant 行 + 写水位线 + XADD auth:kick-requests，SSO 消费后发 backchannel logout
builder.Services.AddHostedService<KickRequestConsumer>();

builder.Services.AddSingleton<SsoAuthenticationStateCache>();
builder.Services.AddScoped<AuthenticationStateProvider, SsoAuthenticationStateProvider>();
builder.Services.AddLadpContext();

// LDAP 限流 / 域解析 / 断言与模拟登录依赖（LdapLoginThrottle 无作用域状态，单例即可）
builder.Services.AddSingleton<ILoginFailureCounter, RedisLoginFailureCounter>();
builder.Services.AddSingleton<LdapLoginThrottle>();
builder.Services.AddScoped<DomainAccountResolver>();
builder.Services.AddScoped<JtiReplayCache>();
builder.Services.AddScoped<ActorPermissionClient>();

builder.Services.AddValidatorsFromAssembly(Assembly.GetEntryAssembly());

//踢人水位线：签发时刻早于 online:kicked-at:* 的 Cookie 一律拒绝（实现在 SsoKickWatermark）
builder.Services.AddSsoKickWatermark();

var app = builder.Build();

// 登录 IP 与 Diagnostics 页面的"仅本机访问"判断读 Connection.RemoteIpAddress：SSO 在网关 / Ingress 之后时它是代理地址，
// 所以把可信代理的 X-Forwarded-For 还原进去。必须在管线最前面（异常处理、HTTPS 重定向之前）；
// 只转发 X-Forwarded-For（不碰 scheme / host，避免影响 IS4 的 issuer 与跳转）；
// 设了 ASPNETCORE_FORWARDEDHEADERS_ENABLED=true 时宿主已处理，这里不重复。可信代理与前提见 ClientIpForwarding
app.UseClientIpForwarding(builder.Configuration);

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();

    app.UseHttpsRedirection();
}

//todo https://github.com/jsakamoto/Toolbelt.Blazor.HeadElement
app.Use(async (context, next) =>
{
    // https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/X-Content-Type-Options
    if (!context.Response.Headers.ContainsKey("X-Content-Type-Options"))
    {
        context.Response.Headers.Add("X-Content-Type-Options", "nosniff");
    }

    //TODO
    //1.Remove X-Frame-Options header
    //2.Control allowed parent pages via CSP frame-ancestors
    // https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/X-Frame-Options
    if (!context.Response.Headers.ContainsKey("X-Frame-Options"))
    {
        context.Response.Headers.Add("X-Frame-Options", "SAMEORIGIN");
    }
    // https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Content-Security-Policy
    var csp = "default-src * 'self'; object-src 'none'; sandbox allow-forms allow-same-origin allow-scripts; base-uri 'self';";//frame-ancestors 'none'; 
    // also consider adding upgrade-insecure-requests once you have HTTPS in place for production
    csp += "upgrade-insecure-requests;";
    csp += "img-src * 'self' data:; script-src 'self' 'unsafe-inline' 'unsafe-eval' * data:;style-src  'self' 'unsafe-inline' *;frame-src *";

    // once for standards compliant browsers
    if (!context.Response.Headers.ContainsKey("Content-Security-Policy"))
    {
        context.Response.Headers.Add("Content-Security-Policy", csp);
    }
    // and once again for IE
    if (!context.Response.Headers.ContainsKey("X-Content-Security-Policy"))
    {
        context.Response.Headers.Add("X-Content-Security-Policy", csp);
    }

    // https://developer.mozilla.org/en-US/docs/Web/HTTP/Headers/Referrer-Policy
    var referrer_policy = "no-referrer";
    if (!context.Response.Headers.ContainsKey("Referrer-Policy"))
    {
        context.Response.Headers.Add("Referrer-Policy", referrer_policy);
    }
    await next();
});

app.UseStaticFiles();
// 默认语种由 Lingua 平台的项目配置（DefaultCulture）决定，宿主不写死任何语种
app.UseLinguaI18n();
app.UseRouting();

#if DEBUG
app.UseCors("AllowAllOrigins");
#endif

// MCP OAuth 2.1 响应处理（RFC 9207 iss、CIMD 防开放重定向），须在 UseIdentityServer 之前包装
app.UseMiddleware<Masa.Auth.Web.Sso.Infrastructure.Mcp.McpAuthorizeResponseMiddleware>();
app.UseMiddleware<Masa.Auth.Web.Sso.Infrastructure.Mcp.McpTokenResponseMiddleware>();

app.UseIdentityServer();
// This cookie policy fixes login issues with Chrome 80+ using HHTP
app.UseCookiePolicy(new CookiePolicyOptions { MinimumSameSitePolicy = SameSiteMode.Lax });

app.UseAuthentication()
   .UseAuthorizationExternal();
app.UseAuthorization();

// RFC 8414 授权服务器元数据（IS4 4.1.2 仅内置 openid-configuration；提供两个端点供 MCP 客户端按任一发现顺序拉取）
app.MapGet("/.well-known/oauth-authorization-server", async (HttpContext httpContext, IdentityServer4.ResponseHandling.IDiscoveryResponseGenerator generator) =>
{
    var baseUrl = httpContext.GetIdentityServerBaseUrl();
    var issuer = httpContext.GetIdentityServerIssuerUri();
    var doc = await generator.CreateDiscoveryDocumentAsync(baseUrl, issuer);
    httpContext.Response.Headers["Access-Control-Allow-Origin"] = "*";
    return Results.Json(doc, statusCode: StatusCodes.Status200OK);
}).AllowAnonymous();

app.MapRazorPages();
app.MapControllers();

// 多语言运行状态（匿名，便于运维/流水线探活）：词条版本、SSE 连接、各语种词条数
app.MapLinguaStatus().AllowAnonymous();

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();
