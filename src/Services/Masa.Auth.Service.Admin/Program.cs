// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using MASA.Lingua.SDK.AspNetCore;
using Masa.Auth.Service.Admin.Infrastructure.Auth;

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
                ServerCertificateCustomValidationCallback = (
                    sender,
                    certificate,
                    chain,
                    sslPolicyErrors) =>
                { return true; }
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

await builder.MigrateDbContextAsync<AuthDbContext>(async (context, services) =>
{
    builder.Services.AddOidcCache(publicConfiguration);
    await builder.Services.AddOidcDbContext<AuthDbContext>(async option =>
    {
        await new AuthSeedData().SeedAsync(builder);

        await option.SeedStandardResourcesAsync();
        await option.SyncCacheAsync();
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

//app.UseMiddleware<MasaAuthorizeMiddleware>();
app.UseStackIsolation();
app.UseStackMiddleware();

app.UseCloudEvents();
app.UseEndpoints(endpoints =>
{
    endpoints.MapSubscribeHandler();

    // 多语言运行状态（匿名，便于运维/流水线探活）：词条版本、SSE 连接、各语种词条数
    endpoints.MapLinguaStatus().AllowAnonymous();
});
app.UseHttpsRedirection();

app.Run();