// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

// 旧版 impersonation 整体 [Obsolete]，测试直接引用它是有意的
#pragma warning disable CS0618

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Web;
using IdentityModel;
using IdentityServer4.Models;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Global;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Enums;
using Masa.BuildingBlocks.Service.Caller;
using Masa.Contrib.StackSdks.Isolation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ClientConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.ClientConsts;
using ImpersonationConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.ImpersonationConsts;
using LegacyImpersonationConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.LegacyImpersonationConsts;
using SdkGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;
using SdkGrantTypes = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantTypes;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 旧版 <c>grant_type=impersonation</c>（<see cref="ImpersonationGrantValidator"/>，已过时）。
/// 回 Admin 读票用与 <c>AddAuthClient</c> 相同的 caller 接线，只把底层 HttpClient 换成捕获请求的桩，在线路层断言。
/// 新流程见 <see cref="TokenExchangeGrantValidatorTests"/>。
/// </summary>
public class ImpersonationGrantValidatorTests
{
    static readonly Guid ImpersonatorId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid TargetId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // ---------- 请求校验 ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Missing_impersonation_token_is_rejected_without_calling_Auth(string? impersonationToken)
    {
        using var harness = new Harness();
        var context = harness.CreateContext(impersonationToken);

        await harness.Validator.ValidateAsync(context);

        Assert.True(context.Result.IsError);
        Assert.Equal(SsoErrorCodes.MUST_PROVIDER_IMPERSONATION_TOKEN, context.Result.Error);
        Assert.Equal(0, harness.Http.CallCount);
    }

    [Fact]
    public async Task Auth_rejecting_the_ticket_is_reported_as_invalid_grant()
    {
        // 票据不存在或已过期：Admin 返回非 2xx
        using var harness = new Harness(HttpStatusCode.BadRequest, """{"message":"ImpersonationTokenErrorMessage"}""");
        var context = harness.CreateContext("expired-ticket");

        await harness.Validator.ValidateAsync(context);

        Assert.True(context.Result.IsError);
        Assert.Equal(OidcConstants.TokenErrors.InvalidGrant, context.Result.Error);
        Assert.Equal(1, harness.Http.CallCount);
    }

    [Fact]
    public async Task Auth_returning_an_empty_body_is_reported_as_impersonated_user_not_exist()
    {
        using var harness = new Harness(HttpStatusCode.OK, "null");
        var context = harness.CreateContext("ticket-without-body");

        await harness.Validator.ValidateAsync(context);

        Assert.True(context.Result.IsError);
        Assert.Equal(SsoErrorCodes.IMPERSONATED_USER_NOT_EXIST, context.Result.Error);
    }

    // ---------- 发给 Admin 的请求 ----------

    [Fact]
    public async Task Ticket_is_read_from_Admin_with_the_original_GET_request()
    {
        using var harness = new Harness();
        var context = harness.CreateContext("ticket-123", "Production");

        await harness.Validator.ValidateAsync(context);

        Assert.Equal(HttpMethod.Get, harness.Http.LastMethod);
        Assert.Equal("/api/user/impersonate", harness.Http.LastUri!.AbsolutePath);
        Assert.Equal("ticket-123", harness.Http.Query["ImpersonationToken"]);
        Assert.Equal("Production", harness.Http.Query["Environment"]);
        Assert.Equal(1, harness.Http.CallCount);
    }

    [Fact]
    public async Task Missing_environment_is_sent_as_an_empty_value_like_before()
    {
        using var harness = new Harness();
        var context = harness.CreateContext("ticket-123", environment: null);

        await harness.Validator.ValidateAsync(context);

        Assert.Equal(string.Empty, harness.Http.Query["Environment"]);
    }

    // ---------- 签发结果 ----------

    [Fact]
    public async Task Valid_ticket_issues_the_target_subject_with_impersonation_amr_and_the_impersonator_claim()
    {
        using var harness = new Harness();
        var context = harness.CreateContext("ticket-123");

        await harness.Validator.ValidateAsync(context);

        Assert.False(context.Result.IsError, context.Result.ErrorDescription);

        var subject = context.Result.Subject!;
        Assert.Equal(TargetId.ToString(), subject.FindFirst(JwtClaimTypes.Subject)!.Value);
        Assert.Equal("impersonation", Assert.Single(subject.FindAll(JwtClaimTypes.AuthenticationMethod)).Value);

        var impersonator = Assert.Single(subject.FindAll(LegacyImpersonationConsts.ImpersonatorUserIdClaim));
        Assert.Equal(ImpersonatorId.ToString(), impersonator.Value);
    }

    [Fact]
    public async Task Switching_back_to_the_impersonator_issues_no_impersonator_claim()
    {
        using var harness = new Harness(ticket: new { impersonatorUserId = Guid.Empty, targetUserId = TargetId, isBackToImpersonator = true });
        var context = harness.CreateContext("ticket-back");

        await harness.Validator.ValidateAsync(context);

        Assert.False(context.Result.IsError, context.Result.ErrorDescription);
        Assert.Equal(TargetId.ToString(), context.Result.Subject!.FindFirst(JwtClaimTypes.Subject)!.Value);
        Assert.Empty(context.Result.Subject.FindAll(LegacyImpersonationConsts.ImpersonatorUserIdClaim));
    }

    // ---------- 老项目依赖的字面量 ----------

    [Fact]
    public void Wire_literals_old_projects_depend_on_are_pinned()
    {
        using var harness = new Harness();

        Assert.Equal("impersonation", harness.Validator.GrantType);
        Assert.Equal("impersonation", SdkGrantType.IMPERSONATION);
        Assert.Equal(
            "https://masastack.com/security/identity/claims/impersonatorUserId",
            LegacyImpersonationConsts.ImpersonatorUserIdClaim);
    }

    // ---------- 客户端配置 ----------

    [Fact]
    public void Legacy_grant_is_not_offered_to_new_clients_of_any_type()
    {
        foreach (var clientType in Enum.GetValues<ClientTypes>())
        {
            Assert.DoesNotContain(SdkGrantType.IMPERSONATION, ClientConsts.GetApplicableGrantTypes(clientType));
        }
    }

    // ---------- 过时标记 ----------

    [Fact]
    public void Every_restored_legacy_member_is_marked_obsolete()
    {
        var legacyMembers = new (string Name, MemberInfo? Member)[]
        {
            ("Contracts: ImpersonateOutput", typeof(Masa.Auth.Contracts.Admin.Subjects.ImpersonateOutput)),
            ("Contracts: LegacyImpersonationConsts.ImpersonatorUserIdClaim", Field(typeof(LegacyImpersonationConsts), "ImpersonatorUserIdClaim")),
            ("Contracts: CacheKey.ImpersonationUserKey", typeof(Masa.Auth.Contracts.Admin.Infrastructure.Constants.CacheKey).GetMethod("ImpersonationUserKey")),
            ("Contracts: UserFriendlyExceptionCodes.IMPERSONATION_TOKEN_ERROR_MESSAGE", Field(typeof(Masa.Auth.Contracts.Admin.UserFriendlyExceptionCodes), "IMPERSONATION_TOKEN_ERROR_MESSAGE")),
            ("SSO: ImpersonationGrantValidator", typeof(ImpersonationGrantValidator)),
            ("SSO: LegacyImpersonationTicket", typeof(ImpersonationGrantValidator).Assembly.GetType("Masa.Auth.Web.Sso.Infrastructure.Validations.LegacyImpersonationTicket")),
            ("SSO: SsoErrorCodes.MUST_PROVIDER_IMPERSONATION_TOKEN", Field(typeof(SsoErrorCodes), "MUST_PROVIDER_IMPERSONATION_TOKEN")),
            ("SSO: SsoErrorCodes.IMPERSONATED_USER_NOT_EXIST", Field(typeof(SsoErrorCodes), "IMPERSONATED_USER_NOT_EXIST")),
            ("Framework: GrantType.IMPERSONATION", Field(typeof(SdkGrantType), "IMPERSONATION")),
            ("Framework: GrantTypes.Impersonation", typeof(SdkGrantTypes).GetProperty("Impersonation")),
        };

        var notFound = legacyMembers.Where(m => m.Member is null).Select(m => m.Name).ToList();
        Assert.True(notFound.Count == 0, $"Legacy members not found (renamed or removed?): {string.Join(", ", notFound)}");

        var notObsolete = legacyMembers
            .Where(m => m.Member!.GetCustomAttribute<ObsoleteAttribute>() is null)
            .Select(m => m.Name)
            .ToList();
        Assert.True(notObsolete.Count == 0, $"Legacy members missing [Obsolete]: {string.Join(", ", notObsolete)}");
    }

    [Fact]
    public void Current_token_exchange_flow_is_not_marked_obsolete()
    {
        Assert.Null(typeof(TokenExchangeGrantValidator).GetCustomAttribute<ObsoleteAttribute>());
        Assert.Null(Field(typeof(SdkGrantType), "TOKEN_EXCHANGE")!.GetCustomAttribute<ObsoleteAttribute>());
        Assert.Null(typeof(SdkGrantTypes).GetProperty("TokenExchange")!.GetCustomAttribute<ObsoleteAttribute>());
        Assert.Null(Field(typeof(ImpersonationConsts), "SubjectTokenTypeUserId")!.GetCustomAttribute<ObsoleteAttribute>());
    }

    static FieldInfo? Field(Type type, string name) => type.GetField(name, BindingFlags.Public | BindingFlags.Static);

    // ---------- 测试装置 ----------

    sealed class Harness : IDisposable
    {
        readonly ServiceProvider _provider;

        public CapturingHandler Http { get; }

        public ImpersonationGrantValidator Validator { get; }

        public Harness(HttpStatusCode status = HttpStatusCode.OK, string? body = null, object? ticket = null)
        {
            TestI18n.EnsureInitialized();

            body ??= JsonSerializer.Serialize(ticket ?? new
            {
                impersonatorUserId = ImpersonatorId,
                targetUserId = TargetId,
                isBackToImpersonator = false
            });
            Http = new CapturingHandler(status, body);

            // 与 AddAuthClient 相同的 caller 接线
            var name = Masa.Contrib.StackSdks.Auth.Constants.DEFAULT_CLIENT_NAME;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddCaller(name, callerBuilder => callerBuilder
                .UseHttpClient(client => client.BaseAddress = "https://auth.test")
                .AddMiddleware<EnvironmentCallerMiddleware>()
                .UseAuthentication());
            services.Configure<HttpClientFactoryOptions>(name, options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = Http));
            _provider = services.BuildServiceProvider();

            Validator = new ImpersonationGrantValidator(
                _provider.GetRequiredService<ICallerFactory>(),
                NullLogger<ImpersonationGrantValidator>.Instance);
        }

        public ExtensionGrantValidationContext CreateContext(string? impersonationToken, string? environment = "Staging")
        {
            var raw = new System.Collections.Specialized.NameValueCollection();
            if (impersonationToken is not null)
                raw["impersonationToken"] = impersonationToken;
            if (environment is not null)
                raw["environment"] = environment;

            return new ExtensionGrantValidationContext
            {
                Request = new ValidatedTokenRequest
                {
                    Client = new Client { ClientId = "legacy-portal", AllowedGrantTypes = { SdkGrantType.IMPERSONATION } },
                    GrantType = SdkGrantType.IMPERSONATION,
                    Raw = raw
                }
            };
        }

        public void Dispose() => _provider.Dispose();
    }

    sealed class CapturingHandler : HttpMessageHandler
    {
        readonly HttpStatusCode _status;
        readonly string _body;

        public CapturingHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public int CallCount { get; private set; }

        public HttpMethod? LastMethod { get; private set; }

        public Uri? LastUri { get; private set; }

        public System.Collections.Specialized.NameValueCollection Query => HttpUtility.ParseQueryString(LastUri!.Query);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastMethod = request.Method;
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}
