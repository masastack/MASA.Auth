// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using MASA.Lingua.SDK.AspNetCore;
using Masa.Auth.Contracts.Admin.Mcp;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Infrastructure.Auth;
using Masa.Auth.Service.Admin.Mcp;
using Masa.Auth.Service.Admin.Mcp.Registration;
using Masa.Auth.Service.Admin.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

var builder = WebApplication.CreateBuilder(args);

ValidatorOptions.Global.LanguageManager = new MasaLanguageManager();
GlobalValidationOptions.SetDefaultCulture("zh-CN");

var project = MasaStackProject.Auth;
await builder.Services.AddMasaStackConfigAsync(project, MasaStackApp.Service, callerAction: dccCallerBuilder => dccCallerBuilder.UseAuthentication());

var masaStackConfig = builder.Services.GetMasaStackConfig();
var masaConfiguration = builder.Services.GetMasaConfiguration();
var publicConfiguration = masaConfiguration.ConfigurationApi.GetPublic();
var identityServerUrl = masaStackConfig.GetSsoDomain();
StackExchangeRedisInstrumentation redisInstrumentation = default!;
#if DEBUG
identityServerUrl = "https://localhost:18201";
#endif

// 只读 MCP Server：CanonicalUri 由 Auth 服务域名 + 固定 mcpPath 路由派生，是 OAuth 资源逻辑标识（aud / resource 参数）。
// 启动时经 McpResourceRegistrationService 幂等投影同名 ApiResource、工具声明的 ApiScope 与 RBAC 权限并刷新 Redis 目录供 SSO 读取。
const string mcpPath = "/mcp";
var mcpCanonicalUri = $"{masaStackConfig.GetAuthServiceDomain().TrimEnd('/')}{mcpPath}";
var mcpAppId = masaStackConfig.GetServiceId(project);

builder.Services.AddAutoInject();
builder.Services.AddDaprClient();

builder.Services.AddObjectStorage(option => option.UseAliyunStorage());

builder.Services.AddObservable(builder.Logging, new MasaObservableOptions
{
    ServiceNameSpace = builder.Environment.EnvironmentName,
    ServiceVersion = masaStackConfig.Version,
    ServiceName = masaStackConfig.GetServiceId(project),
    Layer = masaStackConfig.Namespace,
    ServiceInstanceId = builder.Configuration.GetValue<string>("HOSTNAME")!
}, masaStackConfig.OtlpUrl, traceInstrumentConfig: traceBuilder =>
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

builder.Services.AddMasaIdentity(options =>
{
    options.Environment = IdentityClaimConsts.ENVIRONMENT;
    options.UserName = IdentityClaimConsts.USER_NAME;
    options.UserId = IdentityClaimConsts.USER_ID;
    options.Mapping(nameof(MasaUser.CurrentTeamId), IdentityClaimConsts.CURRENT_TEAM);
    options.Mapping(nameof(MasaUser.StaffId), IdentityClaimConsts.STAFF);
    options.Mapping(nameof(MasaUser.Account), IdentityClaimConsts.ACCOUNT);
});
builder.Services
    .AddScoped<IAuthorizationMiddlewareResultHandler, CodeAuthorizationMiddlewareResultHandler>()
    .AddSingleton<IAuthorizationHandler, DefaultRuleCodeAuthorizationHandler>()
    .AddSingleton<IAuthorizationPolicyProvider, DefaultRuleCodePolicyProvider>()
    .AddAuthorization(options =>
    {
        var defaultPolicy = new AuthorizationPolicyBuilder()
            // Remove if you don't need the user to be authenticated
            .RequireAuthenticatedUser()
            .AddRequirements(new DefaultRuleCodeRequirement(project))
            .Build();
        options.DefaultPolicy = defaultPolicy;
    })
    .AddAuthentication(options =>
    {
        // 默认 scheme 仍是 "Bearer"，内部改为 PolicyScheme 按令牌形状转发：
        // JWT（三段）走本地验签（行为同前），Reference 客户端的 opaque 令牌走 SSO /connect/introspection
        // （踢人删行后下一次请求即 401）。introspection 密钥未配置时与历史行为完全一致。
        // 详见 Infrastructure/Auth/MixedBearerAuthentication.cs 与 docs/sso-online-user-kick.md 第 6 节
        options.DefaultAuthenticateScheme = AuthSchemes.Bearer;
        options.DefaultChallengeScheme = AuthSchemes.Bearer;
    })
    .AddMixedBearerAuthentication(
        identityServerUrl,
        masaConfiguration.ConfigurationApi.GetDefault(),
        options =>
        {
            options.Authority = identityServerUrl;
            options.RequireHttpsMetadata = false;
            //options.Audience = "";
            options.TokenValidationParameters.ValidateAudience = false;
            options.MapInboundClaims = false;

            options.BackchannelHttpHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = MixedBearerAuthenticationExtensions.AcceptIntranetCertificate
            };
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = ctx =>
                {
                    if (McpAuthResponses.IsMcpRestrictedToken(ctx.Principal, mcpCanonicalUri))
                    {
                        ctx.Fail("Token is restricted to the MCP resource endpoint and cannot be used as an Admin Bearer token.");
                    }
                    return Task.CompletedTask;
                }
            };
        });
// 多语言词条改由 Lingua 平台（MASA.Lingua）统一管理与热更新：
// MASA I18n 的调用链（静态 I18n.T / II18n<T> / UserFriendlyException 错误码 / FluentValidation / UseI18n 语言协商）不变，
// 词条来源变为「Lingua 发布的 {culture}.json（SSE 实时通知 + 空闲对账兜底，发布后秒级~60s 生效）」，
// 输出目录 Assets/I18n 下的 JSON 即离线兜底（构建拷入仓库快照，Lingua 同步的最新版本原地覆盖）。
builder.Services.AddLinguaMasaI18n(options =>
{
    //ProjectCode 按 MASA_STACK 推导(service.id,如 auth-service-staging),离线目录固定;
    //环境差异配置与 WriteKey 走 DCC(唯一密钥来源,不入仓库)
    options.ProjectCode = masaStackConfig.GetId(project, MasaStackApp.Service);
    options.LocalJsonDirectory = "Assets/I18n";
    masaConfiguration.ConfigurationApi.GetDefault().GetSection("Lingua").Bind(options);
});

// 多语言诊断（SDK 内置）：状态快照 + 启动结论日志，不依赖业务代码；端点由 MapLinguaStatus 暴露
builder.Services.AddLinguaDiagnostics();

builder.Services.AddDynamicRoleServices();

// MCP 资源服务器鉴权基建由纯 OAuth 类库 Masa.Auth.Mcp.AspNetCore 提供（零项目引用，外部业务服务同样一行 AddMasaAuthMcp 接入）：
// 内含严格 aud 的 mcp_jwt 验签、401 resource_metadata 挑战、PRM、标准 introspection 撤销检查（SSO 统一判踢人/Agent 水位线）与工具级 scope step-up。
// Admin 自身的 RBAC 注册进程内本地实现：直接走 IMcpPermissionEvaluator 查本库（用 AppId 定位权限），不经过远程 HTTP。
builder.Services.AddMasaAuthMcp(options =>
{
    options.Resource = mcpCanonicalUri;
    options.Authority = identityServerUrl;
    options.Path = mcpPath;
    options.DisplayName = "MASA Auth Admin MCP";
    options.ToolAssemblies.Add(typeof(UserAndRoleQueryTools).Assembly);

    // 与普通混合 Bearer 一致：内省凭据只从 DCC 默认配置读取（AddMasaStackConfigAsync 后不在根 IConfiguration 节），显式赋给 SDK options
    var dccConfiguration = masaConfiguration.ConfigurationApi.GetDefault();
    options.IntrospectionClientId = dccConfiguration[MixedBearerAuthenticationExtensions.IntrospectionClientIdConfigKey];
    options.IntrospectionClientSecret = dccConfiguration[MixedBearerAuthenticationExtensions.IntrospectionClientSecretConfigKey];
    options.IntrospectionCacheSeconds = dccConfiguration.GetValue<int>(MixedBearerAuthenticationExtensions.IntrospectionCacheSecondsConfigKey, 0);
});
builder.Services.AddScoped<IMcpPermissionEvaluator, McpPermissionEvaluator>();
builder.Services.AddScoped<IMcpToolPermissionChecker>(sp =>
    new LocalMcpToolPermissionChecker(sp.GetRequiredService<IMcpPermissionEvaluator>(), mcpAppId));
builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithTools<UserAndRoleQueryTools>()
    .WithTools<PermissionDiagnosisTools>();

MapsterAdapterConfig.TypeAdapter();

var clientName = builder.Configuration.GetValue<string>("HOSTNAME") ?? masaStackConfig.GetServiceId(project);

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
    Password = masaStackConfig.RedisModel.RedisPassword,
    ClientName = clientName
};

builder.Services.AddMultilevelCache(options => options.UseStackExchangeRedisCache(redisOption, connectConfig: connect => redisInstrumentation.AddConnection(connect)));
builder.Services.AddAuthClientMultilevelCache(redisOption, connectConfig: connect => redisInstrumentation.AddConnection(connect));
builder.Services.AddDccClient(redisOption, connectConfig: connect => redisInstrumentation.AddConnection(connect));

var mux = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync((StackExchange.Redis.ConfigurationOptions)redisOption);
redisInstrumentation.AddConnection(mux);
builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(mux);

builder.Services.AddHttpClient("SsoAddr", client =>
{
    client.BaseAddress = new Uri(identityServerUrl);
    client.Timeout = TimeSpan.FromSeconds(10);
});

//模拟登录代理的机密客户端凭据，只从 DCC 读取：auth-service 应用下 JSON 配置对象 "Impersonation"
//（{"ClientId":"...","ClientSecret":"...","Scope":"openid profile"}，Scope 可选，留空即 openid profile；
// 客户端建法见 docs/sso-impersonation.md 2.1）。
//appsettings/环境变量不生效——AddMasaStackConfigAsync 后其值不在配置根节，须走 GetDefault()（同上 Lingua）。
builder.Services.Configure<ImpersonationClientOptions>(
    masaConfiguration.ConfigurationApi.GetDefault().GetSection(ImpersonationClientOptions.SectionName));

//Webhook 推送:超时收紧,避免目标不可达时拖住保存流程
builder.Services.AddHttpClient("Webhook", client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services
            .AddPmClient(masaStackConfig.GetPmServiceDomain())
            .AddSchedulerClient(masaStackConfig.GetSchedulerServiceDomain())
            .AddMcClient(masaStackConfig.GetMcServiceDomain())
            .AddLadpContext()
            .AddElasticsearchAutoComplete();
//todo when scheduler is unready, this code should not run
await builder.Services.AddSchedulerJobAsync();
builder.Services.AddBackgroundJob(options =>
{
    options.UseInMemoryDatabase();
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowSpecificOrigins", policy =>
    {
        policy.WithOrigins("https://localhost:18100") //support wasm client 
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

builder.Services
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
.AddEndpointsApiExplorer()
.AddSwaggerGen(options =>
{
    var xmlFilename = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, xmlFilename));
    options.OrderActionsBy(o => o.GroupName);
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "MASA Auth API",
        Version = "v1",
        Description = "",
        TermsOfService = new Uri("https://www.masastack.com"),
        Contact = new OpenApiContact
        {
            Name = "MASA Stack",
            Url = new Uri("https://www.masastack.com/aboutus#aboutus_contactus")
        }
    });
    // 标准 HTTP Bearer 方案：Swagger UI 自带的 Authorize 弹窗里只需粘贴 access_token（无需手写 "Bearer " 前缀），
    // 请求时由 Swagger UI 自动加上 Authorization: Bearer {token}
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme()
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "粘贴由 SSO 签发的 access_token（不需要加 \"Bearer \" 前缀）。",
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
})
.AddValidatorsFromAssembly(Assembly.GetEntryAssembly())
.AddValidatorsFromAssemblies(new Assembly[] { typeof(PasswordValidator).Assembly, typeof(ResetUserPasswordValidator).Assembly })
.AddDomainEventBus(dispatcherOptions =>
{
    dispatcherOptions
    .UseIntegrationEventBus<IntegrationEventLogService>(options => options.UseDapr().UseEventLog<AuthDbContext>())
    .UseEventBus(eventBusBuilder =>
    {
        eventBusBuilder.UseMiddleware(typeof(ValidatorMiddleware<>));
    })
    .UseUoW<AuthDbContext>(dbOptions =>
    {
        dbOptions.UseDbSql(masaStackConfig.GetDbType());
        dbOptions.UseFilter();
    })
    .UseRepository<AuthDbContext>();
});

await builder.Services.AddStackIsolationAsync(project.Name);

builder.Services.AddStackMiddleware();
// Agent / MCP 目录与注册服务显式注册（不依赖扫描约定）
builder.Services.AddScoped<AgentRevocationDomainService>();
builder.Services.AddScoped<AgentCatalogSyncService>();
builder.Services.AddScoped<McpResourceCatalogSyncService>();
builder.Services.AddScoped<McpResourceRegistrationService>();

await builder.MigrateDbContextAsync<AuthDbContext>(async (context, services) =>
{
    builder.Services.AddOidcCache(publicConfiguration);
    await builder.Services.AddOidcDbContext<AuthDbContext>(async option =>
    {
        await new AuthSeedData().SeedAsync(builder);

        await option.SeedStandardResourcesAsync();

        // Auth 自身 /mcp 通过 McpResourceRegistrationService 幂等投影 ApiResource/ApiScope/RBAC 权限，
        // 同步权限缓存；仅当 mcp 标记或 scope 绑定实际变化时才刷新 Redis MCP 资源目录。
        // Element Code 与 scope 名一致，幂等复用 (SystemId, WebAppId, Code) 对应行。
        var mcpRegistrationService = services.GetRequiredService<McpResourceRegistrationService>();
        await mcpRegistrationService.RegisterAsync(new McpResourceRegistration
        {
            Resource = mcpCanonicalUri,
            DisplayName = "MASA Auth MCP",
            Description = "MASA Auth 只读诊断 MCP 资源",
            SystemId = project.Name,
            AppId = mcpAppId,
            WebAppId = masaStackConfig.GetWebId(project),
            PermissionGroupCode = "mcp",
            PermissionGroupName = "MCP",
            Scopes = new List<McpScopeRegistration>
            {
                new() { Name = AuthMcpScopes.UserRead, DisplayName = "Auth MCP 用户查询", Description = "MASA Auth MCP 用户资料与用户角色只读查询" },
                new() { Name = AuthMcpScopes.RoleRead, DisplayName = "Auth MCP 角色查询", Description = "MASA Auth MCP 角色与角色成员只读查询" },
                new() { Name = AuthMcpScopes.PermissionRead, DisplayName = "Auth MCP 权限诊断", Description = "MASA Auth MCP 用户权限与菜单诊断" }
            }
        });

        await option.SyncCacheAsync();

        // 全量对账共享 Redis Agent 目录 Hash（SSO 直接读 Hash，不走 HTTP 回调；先确保表已建好）
        await services.GetRequiredService<AgentCatalogSyncService>().RebuildAllAsync();
    });
});

var app = builder.AddServices(options =>
{
    options.DisableAutoMapRoute = true; // todo :remove it before v1.0
    options.GetPrefixes = new() { "Get", "Select", "Find" };
    options.PostPrefixes = new() { "Post", "Add", "Create", "Send" };
});

// 默认语种由 Lingua 平台的项目配置（DefaultCulture）决定，宿主不写死任何语种。
// UseLinguaI18n 内部仍调用 MASA 的 UseI18n，只在请求本地化的 provider 链末尾补一层「平台默认语种」兜底。
app.UseLinguaI18n();

app.UseMasaExceptionHandler(opt =>
{
    opt.ExceptionHandler = context =>
    {
        // 获取日志记录器
        var logger = context.HttpContext?.RequestServices.GetService<ILogger<Program>>();
        var httpContext = context.HttpContext;

        // 记录异常
        logger?.LogError(context.Exception, "Unhandled exception occurred. Path: {Path}, Method: {Method}, User: {User}",
            httpContext?.Request.Path,
            httpContext?.Request.Method,
            httpContext?.User?.Identity?.Name ?? "Anonymous");

        if (context.Exception is ValidationException validationException)
        {
            var errorMessage = validationException.Errors.Select(err => err.ToString()).FirstOrDefault() ?? "Validation failed";
            context.ToResult(errorMessage);
        }
        else if (context.Exception is UserStatusException userStatusException)
        {
            context.ToResult(userStatusException.Message, (int)MasaAuthHttpStatusCode.UserStatusException);
        }
    };
});

// Configure the HTTP request pipeline.
if (!app.Environment.IsProduction())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "v1");
    });
}

app.UseStaticFiles();
app.UseRouting();

app.UseCors("AllowSpecificOrigins");

app.UseAuthentication();
app.UseAuthorization();
app.UseMasaAuthMcp();

//app.UseMiddleware<MasaAuthorizeMiddleware>();
app.UseStackIsolation();
app.UseStackMiddleware();

app.UseCloudEvents();
app.UseEndpoints(endpoints =>
{
    endpoints.MapSubscribeHandler();

    // 多语言运行状态（匿名，便于运维/流水线探活）：词条版本、SSE 连接、各语种词条数
    endpoints.MapLinguaStatus().AllowAnonymous();

    // 由 SDK 统一映射匿名 PRM 端点与带 MCP 策略标记的 /mcp 端点（401/403 挑战头由 SDK 认证与结果装饰器输出）
    endpoints.MapMasaAuthMcp();
});
app.UseHttpsRedirection();

app.Run();