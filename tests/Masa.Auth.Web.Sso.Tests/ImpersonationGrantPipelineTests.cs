// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

// 旧版 impersonation 整体 [Obsolete]，测试直接引用它是有意的
#pragma warning disable CS0618

using System.Collections.Specialized;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IdentityServer4.Models;
using IdentityServer4.ResponseHandling;
using IdentityServer4.Services;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Infrastructure.Oidc;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Auth.Web.Sso.Infrastructure.Services;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Masa.BuildingBlocks.Service.Caller;
using Masa.BuildingBlocks.StackSdks.Auth;
using Masa.BuildingBlocks.StackSdks.Auth.Service;
using Masa.Contrib.StackSdks.Isolation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using LegacyImpersonationConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.LegacyImpersonationConsts;
using SdkGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 旧版 <c>grant_type=impersonation</c>（已过时）经真实 IS4 管线（客户端认证 → 请求校验 → 签发）签出的 JWT 形态；
/// 回 Admin 读票的一端用桩，不启 HTTP/DB/Redis。
/// </summary>
public class ImpersonationGrantPipelineTests
{
    const string Issuer = "https://sso.test";
    const string ClientSecret = "client-secret-value";
    static readonly Guid ImpersonatorId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid TargetId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Issues_a_jwt_for_the_target_with_the_impersonator_claim()
    {
        using var host = new Host();

        var result = await host.RequestAsync("legacy-portal");

        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(1, host.Admin.CallCount);

        var payload = Payload(result.AccessToken!);
        Assert.Equal(TargetId.ToString(), payload.GetProperty("sub").GetString());
        Assert.Equal(new[] { "impersonation" }, Amr(payload));
        Assert.Equal(
            ImpersonatorId.ToString(),
            payload.GetProperty(LegacyImpersonationConsts.ImpersonatorUserIdClaim).GetString());
        Assert.False(payload.TryGetProperty("act", out _), payload.GetRawText());
    }

    [Fact]
    public async Task Client_not_registered_for_the_grant_is_rejected_before_the_validator_runs()
    {
        using var host = new Host();

        var result = await host.RequestAsync("other-client");

        Assert.False(result.Succeeded);
        Assert.Equal("unsupported_grant_type", result.Error);
        Assert.Equal(0, host.Admin.CallCount);
    }

    /// <summary>amr 在 JWT 里是数组；兼容单值字符串写法。</summary>
    static string[] Amr(JsonElement payload)
    {
        var amr = payload.GetProperty("amr");
        return amr.ValueKind == JsonValueKind.Array
            ? amr.EnumerateArray().Select(x => x.GetString()!).ToArray()
            : new[] { amr.GetString()! };
    }

    static JsonElement Payload(string jwt)
    {
        var json = Base64UrlEncoder.Decode(jwt.Split('.')[1]);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    sealed record TokenResult(bool Succeeded, string? Error, string? Description, string? AccessToken)
    {
        public string Describe() => $"{Error}: {Description}";
    }

    /// <summary>内存 IS4 宿主：只替换回 Admin 的 HTTP 调用，管线、<see cref="UserProfileService"/> 与 validator 都是真实的。</summary>
    sealed class Host : IDisposable
    {
        readonly ServiceProvider _provider;
        readonly HttpContextAccessor _accessor = new();

        public AdminStub Admin { get; } = new();

        public Host()
        {
            static Client NewClient(string id, string grantType) => new()
            {
                ClientId = id,
                AllowedGrantTypes = new[] { grantType },
                AllowedScopes = { "openid", "profile", "api1" },
                AccessTokenLifetime = 3600,
                ClientSecrets = { new Secret(ClientSecret.Sha256()) }
            };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthentication();
            services.AddSingleton<IHttpContextAccessor>(_accessor);
            services.AddSingleton(DispatchProxy.Create<IAuthClient, StubAuthClient>());
            // UserProfileService 依赖踢人水位线读取：本文件只关心 JWT 形态，没有任何水位线
            services.AddSingleton<IKickWatermarkReader, NoKickWatermark>();
            services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Mcp.IMcpResourceCatalog>(new StubMcpResourceCatalog());

            // 与 AddAuthClient 相同的 caller 接线，底层换成桩
            var callerName = Masa.Contrib.StackSdks.Auth.Constants.DEFAULT_CLIENT_NAME;
            services.AddCaller(callerName, callerBuilder => callerBuilder
                .UseHttpClient(client => client.BaseAddress = "https://auth.test")
                .AddMiddleware<EnvironmentCallerMiddleware>()
                .UseAuthentication());
            services.Configure<HttpClientFactoryOptions>(callerName, options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = Admin));

            services.AddIdentityServer(options => options.IssuerUri = Issuer)
                .AddInMemoryIdentityResources(new IdentityResource[] { new IdentityResources.OpenId(), new IdentityResources.Profile() })
                .AddInMemoryApiScopes(new[] { new ApiScope("api1") })
                .AddInMemoryClients(new[]
                {
                    NewClient("legacy-portal", SdkGrantType.IMPERSONATION),
                    NewClient("other-client", "client_credentials")
                })
                .AddProfileService<UserProfileService>()
                .AddDeveloperSigningCredential(persistKey: false)
                .AddExtensionGrantValidator<ImpersonationGrantValidator>();
            services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(TestRedis.Create());
            services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Agents.IAgentCatalogClient>(new NoopAgentCatalog());

            // 与 Program.cs 一致
            services.Replace(ServiceDescriptor.Transient<ITokenCreationService, JsonClaimTokenCreationService>());

            _provider = services.BuildServiceProvider();
        }

        /// <summary>与 /connect/token 同一条链：客户端认证 → 请求校验 → 响应生成。</summary>
        public async Task<TokenResult> RequestAsync(string clientId)
        {
            var form = new Dictionary<string, string?>
            {
                ["grant_type"] = SdkGrantType.IMPERSONATION,
                ["client_id"] = clientId,
                ["client_secret"] = ClientSecret,
                ["scope"] = "openid profile api1",
                ["impersonationToken"] = "ticket-123",
                ["environment"] = "Staging"
            };

            using var scope = _provider.CreateScope();
            var services = scope.ServiceProvider;

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("sso.test");
            context.Request.Method = "POST";
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(form.ToDictionary(
                pair => pair.Key, pair => new StringValues(pair.Value)));
            _accessor.HttpContext = context;

            var clientResult = await services.GetRequiredService<IClientSecretValidator>().ValidateAsync(context);
            if (clientResult.IsError)
            {
                return new TokenResult(false, clientResult.Error ?? "invalid_client", clientResult.ErrorDescription, null);
            }

            var raw = new NameValueCollection();
            foreach (var pair in form)
            {
                raw[pair.Key] = pair.Value;
            }

            var validation = await services.GetRequiredService<ITokenRequestValidator>()
                .ValidateRequestAsync(raw, clientResult);
            if (validation.IsError)
            {
                return new TokenResult(false, validation.Error, validation.ErrorDescription, null);
            }

            var response = await services.GetRequiredService<ITokenResponseGenerator>().ProcessAsync(validation);
            return new TokenResult(true, null, null, response.AccessToken);
        }

        public void Dispose() => _provider.Dispose();
    }

    /// <summary>Admin 一侧的桩：<c>GET api/user/impersonate</c> 返回固定票据，并记录调用次数。</summary>
    sealed class AdminStub : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            var ticket = JsonSerializer.Serialize(new
            {
                impersonatorUserId = ImpersonatorId,
                targetUserId = TargetId,
                isBackToImpersonator = false
            });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(ticket, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>没有任何踢人水位线与客户端撤销标记。</summary>
    sealed class NoKickWatermark : IKickWatermarkReader
    {
        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub) => Task.FromResult<long?>(null);

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => Task.FromResult(false);
    }

    /// <summary><see cref="UserProfileService"/> 只会取目标用户的自定义 claim，这里没有。</summary>
    class StubAuthClient : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_UserService"
                ? DispatchProxy.Create<IUserService, StubUserService>()
                : throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}");
    }

    class StubUserService : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IUserService.GetClaimValuesAsync))
            {
                throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}");
            }

            // Task<T> 的空实例，T 取方法的实际返回类型
            var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, new[] { Activator.CreateInstance(resultType) });
        }
    }
}
