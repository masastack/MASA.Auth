// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Collections.Specialized;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using IdentityModel;
using IdentityServer4;
using IdentityServer4.Configuration;
using IdentityServer4.Models;
using IdentityServer4.ResponseHandling;
using IdentityServer4.Services;
using IdentityServer4.Stores;
using IdentityServer4.Validation;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Masa.Auth.Web.Sso.Infrastructure.Oidc;
using Masa.Auth.Web.Sso.Infrastructure.Services;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Masa.BuildingBlocks.StackSdks.Auth;
using Masa.Contrib.StackSdks.Caller;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;
using Xunit;
using GrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 内存真实 IS4 管线验证 Agent OBO、自主 client_credentials、MCP resource/aud、OAuth 2.1 收紧与人类登录故障隔离。
/// 只替换进程外 I/O 桩（Admin Agent 信息 RPC、Admin 用户状态 RPC、Redis 水位线），管线 validator / 裁剪 / 签发组件均为生产实现。
/// </summary>
public class McpAgentPipelineTests
{
    internal const string Issuer = "https://sso.test";
    internal const string AgentClientId = "agent-app";
    internal const string AgentSecret = "agent-secret-value";
    internal const string HrResource = "https://mcp-hr.example.com/";
    internal const string MsgResource = "https://mcp-msg.example.com/";
    static readonly Guid UserId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    static readonly Guid AgentId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public async Task Agent_obo_issues_delegated_token_with_user_sub_act_agent_and_target_aud()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");
        var form = OboForm(subjectToken, scope: "mcp.hr.read mcp.hr.write", resource: HrResource);

        var result = await host.RequestAsync(form);

        Assert.True(result.Succeeded, result.Describe());
        Assert.Null(result.RefreshToken);
        Assert.InRange(result.AccessTokenLifetime, 1, 900); // TTL 上限 900s

        var payload = DecodeJwtPayload(result.AccessToken!);
        Assert.Equal(UserId.ToString(), payload.GetProperty("sub").GetString());

        // act 必须是 JSON 对象 {"sub": agentId}，不是转义字符串
        var act = payload.GetProperty("act");
        Assert.Equal(JsonValueKind.Object, act.ValueKind);
        Assert.Equal(AgentId.ToString(), act.GetProperty("sub").GetString());
        Assert.Equal(AgentId.ToString(), payload.GetProperty("agent_id").GetString());

        var scopes = GetScopes(payload);
        Assert.Equal(2, scopes.Count);
        Assert.Contains("mcp.hr.read", scopes);
        Assert.Contains("mcp.hr.write", scopes);

        var audiences = GetAudiences(payload);
        Assert.Contains(HrResource, audiences);
        Assert.DoesNotContain(MsgResource, audiences);
    }

    [Fact]
    public async Task Agent_obo_without_scope_takes_target_resource_scopes_not_other_audiences()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");
        var form = OboForm(subjectToken, scope: null, resource: HrResource);

        var result = await host.RequestAsync(form);
        Assert.True(result.Succeeded, result.Describe());

        var scopes = GetScopes(DecodeJwtPayload(result.AccessToken!));
        Assert.Equal(new[] { "mcp.hr.read", "mcp.hr.write" }, scopes.OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Agent_obo_rejects_public_client_nested_act_and_disabled_agent()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");

        // 1. 非机密公共客户端不能作为 Agent actor 做 OBO（无客户端凭据背书）
        var pubForm = OboForm(subjectToken, "mcp.hr.read", HrResource);
        pubForm["client_id"] = "public-exchange";
        pubForm.Remove("client_secret");
        var r1 = await host.RequestAsync(pubForm);
        Assert.False(r1.Succeeded);

        // 2. subject_token 已含 act（嵌套委派）
        var nested = await host.MintUserSubjectTokenAsync("user-web", includeAct: true);
        var r2 = await host.RequestAsync(OboForm(nested, "mcp.hr.read", HrResource));
        Assert.False(r2.Succeeded);

        // 3. Agent 停用
        host.Catalog.AgentEnabled = false;
        var r3 = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));
        Assert.False(r3.Succeeded);
    }

    [Fact]
    public async Task Agent_obo_rejects_client_not_bound_to_agent()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");

        var form = OboForm(subjectToken, "mcp.hr.read", HrResource);
        form["client_id"] = "unbound-svc";
        form["client_secret"] = "unbound-secret";
        var result = await host.RequestAsync(form);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Agent_obo_rejects_resource_from_another_audience_with_invalid_target()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");
        var form = OboForm(subjectToken, "mcp.hr.read", MsgResource);
        var result = await host.RequestAsync(form);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Agent_obo_fails_closed_when_subject_watermark_cannot_be_read()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");

        host.KickReader.ThrowOnRead = true;
        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));
        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error); // 返回 OAuth 协议错误码，而不是未处理异常导致 HTTP 500
        Assert.Contains("watermark unavailable", result.Description ?? "");
    }

    [Fact]
    public async Task Agent_obo_rejects_subject_token_hit_by_kick_watermark()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web");

        host.KickReader.Revoked = true;
        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));
        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task Agent_obo_preserves_subject_auth_time_and_sid()
    {
        using var host = new Host();
        var originalAuthTime = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds();
        var subjectToken = await host.MintRawSubjectTokenAsync(new[]
        {
            new Claim("sub", UserId.ToString()),
            new Claim("auth_time", originalAuthTime.ToString(), "http://www.w3.org/2001/XMLSchema#integer64"),
            new Claim("sid", "session-obo-preserve")
        });

        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));

        Assert.True(result.Succeeded, result.Describe());
        var payload = DecodeJwtPayload(result.AccessToken!);
        Assert.Equal(originalAuthTime, long.Parse(payload.GetProperty("auth_time").ToString()));
        Assert.Equal("session-obo-preserve", payload.GetProperty("sid").GetString());
        Assert.Equal(UserId.ToString(), payload.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task Agent_obo_rejects_subject_token_without_auth_time()
    {
        using var host = new Host();
        var subjectToken = await host.MintRawSubjectTokenAsync(new[]
        {
            new Claim("sub", UserId.ToString())
        });

        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
        Assert.Contains("auth_time", result.Description ?? "");
    }

    [Fact]
    public async Task Human_token_without_resource_never_calls_agent_catalog_and_survives_catalog_outage()
    {
        using var host = new Host();
        host.Catalog.ThrowOnResolve = true; // 模拟 Admin Agent 目录接口宕机

        var result = await host.RequestAsync(new Dictionary<string, string?>
        {
            ["grant_type"] = "test_user_token",
            ["client_id"] = "user-web",
            ["user_id"] = UserId.ToString(),
            ["scope"] = "openid profile"
        });

        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(0, host.Catalog.ResolveCallCount); // 普通人类令牌完全不查 Agent 目录
    }

    [Fact]
    public async Task Autonomous_client_credentials_sets_sub_agent_id_aud_and_resource_scope_ceiling()
    {
        using var host = new Host();
        var form = new Dictionary<string, string?>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = AgentClientId,
            ["client_secret"] = AgentSecret,
            ["resource"] = HrResource,
            ["scope"] = "mcp.hr.read mcp.hr.write"
        };

        var result = await host.RequestAsync(form);

        Assert.True(result.Succeeded, result.Describe());
        var payload = DecodeJwtPayload(result.AccessToken!);
        Assert.Equal(AgentId.ToString(), payload.GetProperty("sub").GetString());
        Assert.Equal(AgentId.ToString(), payload.GetProperty("agent_id").GetString());
        Assert.Equal("agent", payload.GetProperty("principal_type").GetString());
        Assert.False(payload.TryGetProperty("act", out _));
        Assert.False(payload.TryGetProperty("auth_time", out _)); // 机器令牌不伪造人类 auth_time

        var scopes = GetScopes(payload);
        Assert.Equal(2, scopes.Count);
        Assert.Contains("mcp.hr.read", scopes);
        Assert.Contains("mcp.hr.write", scopes);
        Assert.Contains(HrResource, GetAudiences(payload));
        Assert.DoesNotContain(MsgResource, GetAudiences(payload));

        // Agent 停用后 client_credentials 立即被拒
        host.Catalog.AgentEnabled = false;
        var disabled = await host.RequestAsync(form);
        Assert.False(disabled.Succeeded);
    }

    [Fact]
    public async Task Authorize_request_enforces_oauth21_for_mcp_resource_and_narrows_to_target_audience()
    {
        using var host = new Host();
        using var scope = host.CreateScope();
        host.SetupHttpContext(scope.ServiceProvider);

        var userPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", UserId.ToString()),
            new Claim("auth_time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())
        }, "cookie"));

        // 1. plain PKCE 必须被拒
        var plainParams = AuthorizeParams("plain-challenge-123456789012345678901234567890123456789", "plain");
        var validator = scope.ServiceProvider.GetRequiredService<IAuthorizeRequestValidator>();
        var r1 = await validator.ValidateAsync(plainParams, userPrincipal);
        Assert.True(r1.IsError);
        Assert.Equal("invalid_request", r1.Error);

        // 2. 合法 S256：跨资源请求的 mcp.msg.send 被裁掉，只保留目标 HrResource 下的 mcp.hr.read
        var challenge = CreateS256Challenge("my-random-code-verifier-0123456789012345678901234567890123456789");
        var goodParams = AuthorizeParams(challenge, "S256", "mcp.hr.read mcp.msg.send");
        var r2 = await validator.ValidateAsync(goodParams, userPrincipal);
        Assert.False(r2.IsError, $"{r2.Error}: {r2.ErrorDescription}");
        Assert.Contains("mcp.hr.read", r2.ValidatedRequest.RequestedScopes);
        Assert.DoesNotContain("mcp.msg.send", r2.ValidatedRequest.RequestedScopes);

        // 2b. 只请求其它资源的 scope 则整个交集为空，报 invalid_scope
        var wrongAud = AuthorizeParams(challenge, "S256", "mcp.msg.send");
        var r2b = await validator.ValidateAsync(wrongAud, userPrincipal);
        Assert.True(r2b.IsError);
        Assert.Equal("invalid_scope", r2b.Error);

        // 3. response_type 非 code 拒绝
        var badType = AuthorizeParams(challenge, "S256", "mcp.hr.read");
        badType["response_type"] = "token";
        var r3 = await validator.ValidateAsync(badType, userPrincipal);
        Assert.True(r3.IsError);

        // 4. 未知 resource 返回 invalid_target
        var badRes = AuthorizeParams(challenge, "S256", "mcp.hr.read");
        badRes["resource"] = "https://unknown-mcp.example.com/";
        var r4 = await validator.ValidateAsync(badRes, userPrincipal);
        Assert.True(r4.IsError);
        Assert.Equal("invalid_target", r4.Error);
    }

    [Fact]
    public async Task Token_response_middleware_overrides_transient_cimd_failure_to_503()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/connect/token";
        context.Response.Body = new MemoryStream();

        var middleware = new McpTokenResponseMiddleware(async ctx =>
        {
            ctx.Items[CimDClientStore.CimdTransientItemKey] = true;
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"error\":\"invalid_client\"}");
        });

        await middleware.InvokeAsync(context);
        Assert.Equal(503, context.Response.StatusCode);
    }

    [Fact]
    public async Task Authorize_response_middleware_appends_iss_to_redirect_only_and_blocks_cimd_external_redirect()
    {
        // 1. 302 客户端回调带 code → 追加 iss
        var loc1 = await RunAuthorizeMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = "https://client.example.com/cb?code=abc";
            return Task.CompletedTask;
        });
        Assert.StartsWith("https://client.example.com/cb?code=abc", loc1);
        Assert.Contains("iss=", loc1);

        // 2. 本站相对路径跳转（登录页）→ 不追加 iss
        var loc2 = await RunAuthorizeMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = "/account/login?ReturnUrl=%2Fconnect";
            return Task.CompletedTask;
        });
        Assert.Equal("/account/login?ReturnUrl=%2Fconnect", loc2);

        // 3. form_post HTML 响应 → 原样输出不做字符串注入
        var html = "<html><body><form method=\"post\"><input name=\"code\" value=\"abc\" /></form></body></html>";
        var htmlFeature = new TestResponseFeature();
        var htmlContext = new DefaultHttpContext { RequestServices = BuildOptionsProvider() };
        htmlContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(htmlFeature);
        htmlContext.Request.Scheme = "https";
        htmlContext.Request.Host = new HostString("sso.test");
        htmlContext.Request.Path = "/connect/authorize";
        htmlContext.Response.Body = new MemoryStream();
        var mw = new McpAuthorizeResponseMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(html, Encoding.UTF8);
        });
        await mw.InvokeAsync(htmlContext);
        await htmlFeature.FireOnStartingAsync();
        htmlContext.Response.Body.Position = 0;
        using var reader = new StreamReader(htmlContext.Response.Body);
        Assert.Equal(html, await reader.ReadToEndAsync()); // 未被插入 iss 隐藏域

        // 4. CIMD 失败标记 + 外部绝对地址或 //host 协议相对地址 → 强制回本站 /error/500
        foreach (var external in new[] { "https://evil.example.com/cb?error=invalid_client", "//evil.example.com/cb" })
        {
            var loc4 = await RunAuthorizeMiddleware(ctx =>
            {
                ctx.Items[CimDClientStore.CimdFailureFlagKey] = true;
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers.Location = external;
                return Task.CompletedTask;
            });
            Assert.Equal("/error/500", loc4);
        }
    }

    static async Task<string> RunAuthorizeMiddleware(Func<HttpContext, Task> next)
    {
        var feature = new TestResponseFeature();
        var context = new DefaultHttpContext { RequestServices = BuildOptionsProvider() };
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(feature);
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("sso.test");
        context.Request.Path = "/connect/authorize";
        context.Response.Body = new MemoryStream();
        var mw = new McpAuthorizeResponseMiddleware(ctx => next(ctx));
        await mw.InvokeAsync(context);
        await feature.FireOnStartingAsync();
        return context.Response.Headers.Location.ToString();
    }

    sealed class TestResponseFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        readonly List<(Func<object, Task> Callback, object State)> _callbacks = new();
        public TestResponseFeature() { Headers = new HeaderDictionary(); StatusCode = 200; }
        public override void OnStarting(Func<object, Task> callback, object state) => _callbacks.Add((callback, state));
        public async Task FireOnStartingAsync()
        {
            for (var i = _callbacks.Count - 1; i >= 0; i--) await _callbacks[i].Callback(_callbacks[i].State);
        }
    }

    static IServiceProvider BuildOptionsProvider() =>
        new ServiceCollection().AddSingleton(new IdentityServerOptions { IssuerUri = Issuer }).BuildServiceProvider();

    [Fact]
    public async Task Obo_accepts_any_subject_client_and_never_widens_subject_scope()
    {
        using var host = new Host();

        // subject_token 只含 mcp.hr.read：请求更宽的 mcp.hr.write 也绝不能放大
        var narrowToken = await host.MintUserSubjectTokenAsync("user-web", scope: "openid profile mcp.hr.read");
        var result = await host.RequestAsync(OboForm(narrowToken, "mcp.hr.read mcp.hr.write", HrResource));
        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(new[] { "mcp.hr.read" }, GetScopes(DecodeJwtPayload(result.AccessToken!)));
    }

    [Fact]
    public async Task Plain_client_credentials_survives_catalog_outage_and_never_gets_agent_claims()
    {
        using var host = new Host();
        host.Catalog.ThrowOnResolve = true; // 目录 Redis/存储故障

        var result = await host.RequestAsync(new Dictionary<string, string?>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "plain-svc",
            ["client_secret"] = "plain-secret",
            ["scope"] = "api1"
        });

        Assert.True(result.Succeeded, result.Describe());
        var payload = DecodeJwtPayload(result.AccessToken!);
        Assert.False(payload.TryGetProperty("agent_id", out _));
        Assert.False(payload.TryGetProperty("principal_type", out _));
        Assert.False(payload.TryGetProperty("sub", out _)); // 普通 client_credentials 不伪造 sub
    }

    [Fact]
    public async Task Mcp_profile_filters_pii_without_form_resource_and_on_userinfo()
    {
        using var host = new Host();
        var profileService = new UserProfileService(
            DispatchProxy.Create<IAuthClient, UniversalTaskProxy>(),
            new HttpContextAccessor(),
            new StubKickReader(),
            NullLogger<UserProfileService>.Instance,
            DispatchProxy.Create<IConnectionMultiplexer, UniversalTaskProxy>(),
            new StubMcpResourceCatalog("mcp.auth.read"));

        var subject = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", UserId.ToString()),
            new Claim("scope", "mcp.auth.read"), // token 内 scope 命中 MCP 资源目录，即便当前请求表单没带 resource 也必须过滤
            new Claim("phone_number", "13812345678"),
            new Claim("staff_id", "12345"),
            new Claim("agent_id", AgentId.ToString())
        }, "token"));

        foreach (var caller in new[] { IdentityServerConstants.ProfileDataCallers.ClaimsProviderAccessToken, IdentityServerConstants.ProfileDataCallers.UserInfoEndpoint })
        {
            var ctx = new ProfileDataRequestContext(subject, new Client { ClientId = "mcp-client" }, caller, Array.Empty<string>());
            await profileService.GetProfileDataAsync(ctx);
            Assert.Contains(ctx.IssuedClaims, c => c.Type == "sub");
            Assert.Contains(ctx.IssuedClaims, c => c.Type == "agent_id");
            Assert.DoesNotContain(ctx.IssuedClaims, c => c.Type == "phone_number");
            Assert.DoesNotContain(ctx.IssuedClaims, c => c.Type == "staff_id");
        }
    }

    [Fact]
    public async Task AgentCatalogClient_reads_shared_redis_hash_and_returns_null_when_absent()
    {
        var expected = new AgentCatalogEntry
        {
            AgentId = AgentId,
            AgentCode = "test-agent",
            AgentEnabled = true
        };
        var hash = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AgentClientId] = JsonSerializer.Serialize(expected)
        };

        var idb = DispatchProxy.Create<IDatabase, HashStoreDispatchProxy>();
        var idbProxy = (HashStoreDispatchProxy)(object)idb;
        idbProxy.Store = hash;

        var muxProxy = new MuxReturningDbDispatchProxy { Db = idb };
        var mux = DispatchProxy.Create<IConnectionMultiplexer, MuxReturningDbDispatchProxy>();
        ((MuxReturningDbDispatchProxy)(object)mux).Db = idb;

        var client = new Masa.Auth.Web.Sso.Infrastructure.Agents.AgentCatalogClient(
            mux, NullLogger<Masa.Auth.Web.Sso.Infrastructure.Agents.AgentCatalogClient>.Instance);
        var found = await client.ResolveAsync(AgentClientId);
        Assert.NotNull(found);
        Assert.Equal(AgentId, found!.AgentId);

        // 未在 Hash 中登记的普通客户端：返回 null（非异常）
        Assert.Null(await client.ResolveAsync("plain-svc"));

        // 损坏的值：按未绑定返回 null，不向上抛异常
        hash["corrupt-client"] = "{not-json";
        Assert.Null(await client.ResolveAsync("corrupt-client"));
    }

    class HashStoreDispatchProxy : DispatchProxy
    {
        public Dictionary<string, string> Store = new();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "HashGetAsync")
            {
                var field = args![1]!.ToString()!;
                return Task.FromResult(Store.TryGetValue(field, out var v) ? (RedisValue)v : RedisValue.Null);
            }
            return null;
        }
    }

    class MuxReturningDbDispatchProxy : DispatchProxy
    {
        public IDatabase? Db;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Db;
    }

    // ---------------- 工具 ----------------

    static Dictionary<string, string?> OboForm(string subjectToken, string? scope, string resource)
    {
        var form = new Dictionary<string, string?>
        {
            ["grant_type"] = GrantType.TOKEN_EXCHANGE,
            ["client_id"] = AgentClientId,
            ["client_secret"] = AgentSecret,
            ["subject_token"] = subjectToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["resource"] = resource
        };
        if (scope != null) form["scope"] = scope;
        return form;
    }

    static NameValueCollection AuthorizeParams(string challenge, string method, string scope = "mcp.hr.read")
    {
        var p = new NameValueCollection
        {
            ["client_id"] = "mcp-pkce-client",
            ["redirect_uri"] = "https://client.example.com/cb",
            ["response_type"] = "code",
            ["scope"] = scope,
            ["resource"] = HrResource,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = method,
            ["state"] = "xyz"
        };
        return p;
    }

    static string CreateS256Challenge(string verifier)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(verifier));
        return Base64UrlEncoder.Encode(bytes);
    }

    static JsonElement DecodeJwtPayload(string jwt)
    {
        var json = Base64UrlEncoder.Decode(jwt.Split('.')[1]);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    static List<string> GetScopes(JsonElement payload)
    {
        var s = payload.GetProperty("scope");
        return s.ValueKind == JsonValueKind.Array
            ? s.EnumerateArray().Select(x => x.GetString()!).ToList()
            : s.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    static List<string> GetAudiences(JsonElement payload)
    {
        var a = payload.GetProperty("aud");
        return a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()!).ToList() : new List<string> { a.GetString()! };
    }

    // ---------------- 宿主与桩 ----------------

    sealed class StubKickReader : IKickWatermarkReader
    {
        public bool Revoked { get; set; }
        public bool ThrowOnRead { get; set; }

        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        {
            if (ThrowOnRead) throw new TimeoutException("simulated redis watermark outage");
            return Task.FromResult<long?>(Revoked ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() : null);
        }

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId)
        {
            if (ThrowOnRead) throw new TimeoutException("simulated redis watermark outage");
            return Task.FromResult(Revoked);
        }
    }

    sealed class StubActorPermission : ActorPermissionClient
    {
        public StubActorPermission() : base(null!, null!, null!, new TokenProvider(), NullLogger<ActorPermissionClient>.Instance) { }

        public bool ThrowOnGetUser { get; set; }

        public override Task<UserModel?> GetUserAsync(Guid userId, string actorToken)
        {
            if (ThrowOnGetUser) throw new HttpRequestException("simulated admin user service outage");
            return Task.FromResult<UserModel?>(new UserModel { Id = userId, Enabled = true, DisplayName = "u", Account = "u" });
        }
    }

    sealed class TestUserTokenGrantValidator : IExtensionGrantValidator
    {
        public string GrantType => "test_user_token";

        public Task ValidateAsync(ExtensionGrantValidationContext context)
        {
            var userId = context.Request.Raw["user_id"]!;
            var claims = new List<Claim>();
            if (context.Request.Raw["include_act"] == "true")
                claims.Add(new Claim("act", "{\"sub\":\"99999999-9999-9999-9999-999999999999\"}", IdentityServerConstants.ClaimValueTypes.Json));

            context.Result = new GrantValidationResult(userId, "pwd", claims);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Non_mcp_prefixed_catalog_scope_still_forces_single_resource_at_authorize()
    {
        using var host = new Host();
        using var scope = host.CreateScope();
        host.SetupHttpContext(scope.ServiceProvider);
        var userPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", UserId.ToString()),
            new Claim("auth_time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())
        }, "cookie"));

        var challenge = CreateS256Challenge("my-random-code-verifier-0123456789012345678901234567890123456789");
        // "hr.read" 不以 mcp. 开头，但已加入 Host 的 MCP 资源目录与目标资源 ApiScope；不带 resource 请求仍按 MCP 规则拦截
        var missingResource = AuthorizeParams(challenge, "S256", "hr.read");
        missingResource.Remove("resource");

        var validator = scope.ServiceProvider.GetRequiredService<IAuthorizeRequestValidator>();
        var result = await validator.ValidateAsync(missingResource, userPrincipal);

        Assert.True(result.IsError);
        Assert.Equal("invalid_target", result.Error);
    }

    [Fact]
    public async Task OBO_scope_is_intersected_with_agent_granted_scopes_even_when_client_allows_more()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web", scope: "openid profile mcp.hr.read mcp.hr.write");
        // Client.AllowedScopes 同时含 read/write，subject_token 也有 read/write，但 Agent 只被授予了 read → 只签发 read
        host.Catalog.GrantedScopes = new List<string> { "mcp.hr.read" };

        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read mcp.hr.write", HrResource));

        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(new[] { "mcp.hr.read" }, GetScopes(DecodeJwtPayload(result.AccessToken!)));
    }

    [Fact]
    public async Task OBO_with_empty_agent_granted_scopes_is_rejected()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web", scope: "openid profile mcp.hr.read mcp.hr.write");
        host.Catalog.GrantedScopes = new List<string>();

        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read mcp.hr.write", HrResource));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task OBO_with_missing_catalog_entry_fails_closed()
    {
        using var host = new Host();
        var subjectToken = await host.MintUserSubjectTokenAsync("user-web", scope: "openid profile mcp.hr.read");
        // 模拟角色权限刷新失败触发 fail-closed 删除 Redis 目录 field：SSO 查不到 Agent 目录即拒签 OBO
        host.Catalog.Missing = true;

        var result = await host.RequestAsync(OboForm(subjectToken, "mcp.hr.read", HrResource));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Mcp_profile_filters_pii_for_non_mcp_prefixed_catalog_scope()
    {
        var profileService = new UserProfileService(
            DispatchProxy.Create<IAuthClient, UniversalTaskProxy>(),
            new HttpContextAccessor(),
            new StubKickReader(),
            NullLogger<UserProfileService>.Instance,
            DispatchProxy.Create<IConnectionMultiplexer, UniversalTaskProxy>(),
            new StubMcpResourceCatalog("course.profile.read"));

        var subject = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", UserId.ToString()),
            new Claim("scope", "course.profile.read"), // 不以 mcp. 开头，但在 MCP 资源目录中：同样触发 PII 白名单
            new Claim("phone_number", "13812345678"),
            new Claim("staff_id", "12345")
        }, "token"));

        var ctx = new ProfileDataRequestContext(subject, new Client { ClientId = "mcp-client" },
            IdentityServerConstants.ProfileDataCallers.ClaimsProviderAccessToken, Array.Empty<string>());
        await profileService.GetProfileDataAsync(ctx);

        Assert.Contains(ctx.IssuedClaims, c => c.Type == "sub");
        Assert.DoesNotContain(ctx.IssuedClaims, c => c.Type == "phone_number");
        Assert.DoesNotContain(ctx.IssuedClaims, c => c.Type == "staff_id");
    }

    [Fact]
    public void AgentCatalogEntry_deserialized_without_granted_scopes_defaults_to_empty_list()
    {
        var json = "{\"AgentId\":\"" + Guid.NewGuid() + "\",\"AgentCode\":\"legacy\",\"AgentEnabled\":true}";
        var entry = Masa.Auth.Contracts.Admin.Agents.AgentCatalogSerializer.Deserialize(json);
        Assert.NotNull(entry);
        Assert.Empty(entry!.GrantedScopes);
    }

    sealed class FakeAgentCatalog : IAgentCatalogClient
    {
        public bool AgentEnabled { get; set; } = true;
        public bool ThrowOnResolve { get; set; }
        public bool Missing { get; set; }
        public List<string> GrantedScopes { get; set; } = new() { "mcp.hr.read", "mcp.hr.write", "mcp.msg.send" };
        public int ResolveCallCount { get; private set; }

        public Task<AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default)
        {
            ResolveCallCount++;
            if (ThrowOnResolve) throw new InvalidOperationException("simulated redis catalog outage");

            if (clientId == AgentClientId && !Missing)
            {
                return Task.FromResult<AgentCatalogEntry?>(new AgentCatalogEntry
                {
                    AgentId = AgentId,
                    AgentCode = "test-agent",
                    AgentEnabled = AgentEnabled,
                    GrantedScopes = new List<string>(GrantedScopes)
                });
            }
            return Task.FromResult<AgentCatalogEntry?>(null);
        }
    }

    sealed class Host : IDisposable
    {
        readonly ServiceProvider _provider;
        readonly HttpContextAccessor _accessor = new();
        public FakeAgentCatalog Catalog { get; } = new();
        public StubActorPermission ActorPermission { get; } = new();
        public StubKickReader KickReader { get; } = new();

        public IServiceScope CreateScope() => _provider.CreateScope();

        public void SetupHttpContext(IServiceProvider scopedServices)
        {
            var ctx = new DefaultHttpContext { RequestServices = scopedServices };
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("sso.test");
            ctx.Request.Path = "/connect/authorize";
            ctx.Request.Method = "GET";
            _accessor.HttpContext = ctx;
        }

        public Host()
        {
            var agentClient = new Client
            {
                ClientId = AgentClientId,
                ClientName = "Agent App",
                Enabled = true,
                AllowedGrantTypes = new List<string> { "client_credentials", GrantType.TOKEN_EXCHANGE },
                AllowedScopes = new List<string> { "mcp.hr.read", "mcp.hr.write", "mcp.msg.send" },
                ClientSecrets = new List<Secret> { new(AgentSecret.Sha256()) },
                RequireClientSecret = true,
                AccessTokenLifetime = 3600,
                AllowOfflineAccess = false,
                IncludeJwtId = true
            };
            var publicExchange = new Client
            {
                ClientId = "public-exchange",
                Enabled = true,
                AllowedGrantTypes = new List<string> { GrantType.TOKEN_EXCHANGE },
                AllowedScopes = new List<string> { "mcp.hr.read" },
                RequireClientSecret = false,
                IncludeJwtId = true
            };
            var unboundService = new Client
            {
                ClientId = "unbound-svc",
                Enabled = true,
                AllowedGrantTypes = new List<string> { GrantType.TOKEN_EXCHANGE },
                AllowedScopes = new List<string> { "mcp.hr.read" },
                ClientSecrets = new List<Secret> { new("unbound-secret".Sha256()) },
                RequireClientSecret = true,
                IncludeJwtId = true
            };
            var plainService = new Client
            {
                ClientId = "plain-svc",
                Enabled = true,
                AllowedGrantTypes = new List<string> { "client_credentials" },
                AllowedScopes = new List<string> { "api1" },
                ClientSecrets = new List<Secret> { new("plain-secret".Sha256()) },
                RequireClientSecret = true,
                AccessTokenLifetime = 3600,
                AllowOfflineAccess = false,
                IncludeJwtId = true
            };
            var userWeb = new Client
            {
                ClientId = "user-web",
                Enabled = true,
                AllowedGrantTypes = new List<string> { "test_user_token" },
                AllowedScopes = new List<string> { "openid", "profile", "api1", "mcp.hr.read", "mcp.hr.write" },
                RequireClientSecret = false,
                IncludeJwtId = true
            };
            var pkceClient = new Client
            {
                ClientId = "mcp-pkce-client",
                Enabled = true,
                AllowedGrantTypes = new List<string> { "authorization_code" },
                AllowedScopes = new List<string> { "openid", "mcp.hr.read", "mcp.hr.write", "mcp.msg.send", "hr.read" },
                RedirectUris = new List<string> { "https://client.example.com/cb" },
                RequireClientSecret = false,
                RequirePkce = true,
                AllowPlainTextPkce = false,
                AllowOfflineAccess = false
            };

            var apiHr = new IdentityServer4.Models.ApiResource(HrResource) { Scopes = new List<string> { "mcp.hr.read", "mcp.hr.write", "hr.read" } };
            var apiMsg = new IdentityServer4.Models.ApiResource(MsgResource) { Scopes = new List<string> { "mcp.msg.send" } };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthentication();
            services.AddSingleton<IHttpContextAccessor>(_accessor);
            services.AddTransient<StrictRedirectUriValidator>();
            services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
            services.AddSingleton<IAgentCatalogClient>(Catalog);
            services.AddSingleton<IMcpResourceCatalog>(new StubMcpResourceCatalog("mcp.hr.read", "mcp.hr.write", "mcp.msg.send", "hr.read"));
            services.AddSingleton<IKickWatermarkReader>(KickReader);
            services.AddSingleton(DispatchProxy.Create<IConnectionMultiplexer, UniversalTaskProxy>());
            services.AddSingleton(ActorPermission);
            services.AddTransient<ActorPermissionClient>(sp => sp.GetRequiredService<StubActorPermission>());
            services.AddTransient<AgentOBOExchangeSupport>();
            services.AddSingleton<IAuthClient>(DispatchProxy.Create<IAuthClient, UniversalTaskProxy>());

            services.AddIdentityServer(options =>
                {
                    options.IssuerUri = Issuer;
                    options.InputLengthRestrictions.ClientId = 200;
                })
                .AddInMemoryIdentityResources(new IdentityResource[] { new IdentityResources.OpenId(), new IdentityResources.Profile() })
                .AddInMemoryApiScopes(new[]
                {
                    new ApiScope("api1"), new ApiScope("mcp.hr.read"), new ApiScope("mcp.hr.write"), new ApiScope("mcp.msg.send"), new ApiScope("hr.read")
                })
                .AddInMemoryApiResources(new[] { apiHr, apiMsg })
                .AddInMemoryClients(new[] { agentClient, publicExchange, unboundService, plainService, userWeb, pkceClient })
                .AddProfileService<UserProfileService>()
                .AddDeveloperSigningCredential(persistKey: false)
                .AddExtensionGrantValidator<TestUserTokenGrantValidator>()
                .AddExtensionGrantValidator<TokenExchangeGrantValidator>()
                .AddCustomAuthorizeRequestValidator<McpAuthorizeRequestValidator>()
                .AddRedirectUriValidator<McpRedirectUriValidator>();

            services.Replace(ServiceDescriptor.Transient<ITokenCreationService>(sp =>
                ActivatorUtilities.CreateInstance<JsonClaimTokenCreationService>(sp)));

            services.Replace(ServiceDescriptor.Transient<IResourceValidator>(sp =>
                new McpResourceValidator(
                    new IdentityServer4.Validation.DefaultResourceValidator(
                        sp.GetRequiredService<IResourceStore>(),
                        sp.GetRequiredService<IScopeParser>(),
                        NullLogger<IdentityServer4.Validation.DefaultResourceValidator>.Instance),
                    sp.GetRequiredService<IHttpContextAccessor>(),
                    sp.GetRequiredService<IResourceStore>())));

            services.Replace(ServiceDescriptor.Transient<ICustomTokenRequestValidator>(sp =>
                new CustomTokenRequestValidator(
                    null!,
                    NullLogger<CustomTokenRequestValidator>.Instance,
                    sp.GetRequiredService<IKickWatermarkReader>(),
                    sp.GetRequiredService<IAgentCatalogClient>(),
                    sp.GetRequiredService<IResourceStore>(),
                    sp.GetRequiredService<IHttpContextAccessor>(),
                    sp.GetRequiredService<IMcpResourceCatalog>())));

            _provider = services.BuildServiceProvider();
        }

        public async Task<string> MintUserSubjectTokenAsync(string clientId, bool includeAct = false, string scope = "openid profile mcp.hr.read mcp.hr.write")
        {
            var result = await RequestAsync(new Dictionary<string, string?>
            {
                ["grant_type"] = "test_user_token",
                ["client_id"] = clientId,
                ["user_id"] = UserId.ToString(),
                ["include_act"] = includeAct ? "true" : "false",
                ["scope"] = scope,
                // MCP scope 的令牌请求必须带单个 resource（与真实 MCP 客户端换票一致）
                ["resource"] = HrResource
            });
            Assert.True(result.Succeeded, "Mint subject_token failed: " + result.Describe());
            return result.AccessToken!;
        }

        public async Task<string> MintRawSubjectTokenAsync(IEnumerable<Claim> extraClaims)
        {
            using var scope = _provider.CreateScope();
            SetupHttpContext(scope.ServiceProvider);
            var keys = scope.ServiceProvider.GetRequiredService<IKeyMaterialService>();
            var signingCredentials = await keys.GetSigningCredentialsAsync();
            var now = DateTime.UtcNow;
            var claims = new List<Claim>
            {
                new("client_id", "user-web"),
                new("scope", "mcp.hr.read mcp.hr.write")
            };
            claims.AddRange(extraClaims);

            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            handler.OutboundClaimTypeMap.Clear();
            var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: Issuer,
                audience: HrResource,
                claims: claims,
                notBefore: now,
                expires: now.AddMinutes(10),
                signingCredentials: signingCredentials);
            jwt.Header["typ"] = "at+jwt";
            return handler.WriteToken(jwt);
        }

        public async Task<TokenResult> RequestAsync(Dictionary<string, string?> form)
        {
            using var scope = _provider.CreateScope();
            var services = scope.ServiceProvider;
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("sso.test");
            context.Request.Method = "POST";
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(form.ToDictionary(p => p.Key, p => new StringValues(p.Value)));
            _accessor.HttpContext = context;

            var clientResult = await services.GetRequiredService<IClientSecretValidator>().ValidateAsync(context);
            if (clientResult.IsError || clientResult.Client == null)
                return new TokenResult(false, clientResult.Error ?? "invalid_client", clientResult.ErrorDescription, null, null, 0);

            var raw = new NameValueCollection();
            foreach (var pair in form) raw[pair.Key] = pair.Value;

            var validation = await services.GetRequiredService<ITokenRequestValidator>().ValidateRequestAsync(raw, clientResult);
            if (validation.IsError)
                return new TokenResult(false, validation.Error, validation.ErrorDescription, null, null, 0);

            var response = await services.GetRequiredService<ITokenResponseGenerator>().ProcessAsync(validation);
            return new TokenResult(true, null, null, response.AccessToken, response.RefreshToken, response.AccessTokenLifetime);
        }

        public void Dispose() => _provider.Dispose();
    }

    sealed record TokenResult(bool Succeeded, string? Error, string? Description, string? AccessToken, string? RefreshToken, int AccessTokenLifetime)
    {
        public string Describe() => $"{Error}: {Description}";
    }

    class UniversalTaskProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name.StartsWith("get_", StringComparison.Ordinal) == true)
            {
                var subType = targetMethod.ReturnType;
                if (subType.IsInterface)
                    return DispatchProxy.Create(subType, typeof(UniversalTaskProxy));
            }

            if (targetMethod != null && targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;

            if (targetMethod != null && targetMethod.ReturnType.IsGenericType
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var t = targetMethod.ReturnType.GetGenericArguments()[0];
                var empty = t.IsInterface && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)
                    ? Activator.CreateInstance(t)
                    : (t.IsInterface || t.IsAbstract ? null : Activator.CreateInstance(t));
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, new[] { empty });
            }

            if (targetMethod != null && targetMethod.ReturnType.IsInterface)
                return DispatchProxy.Create(targetMethod.ReturnType, typeof(UniversalTaskProxy));

            return null;
        }
    }
}

internal sealed class NoopAgentCatalog : IAgentCatalogClient
{
    public Task<AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentCatalogEntry?>(null);
}

internal sealed class TestResourceStore(Resources resources) : IResourceStore
{
    public Task<IEnumerable<IdentityResource>> FindIdentityResourcesByScopeNameAsync(IEnumerable<string> scopeNames) =>
        Task.FromResult(resources.IdentityResources.Where(i => scopeNames.Contains(i.Name)));
    public Task<IEnumerable<ApiScope>> FindApiScopesByNameAsync(IEnumerable<string> scopeNames) =>
        Task.FromResult(resources.ApiScopes.Where(s => scopeNames.Contains(s.Name)));
    public Task<IEnumerable<ApiResource>> FindApiResourcesByScopeNameAsync(IEnumerable<string> scopeNames) =>
        Task.FromResult(resources.ApiResources.Where(r => r.Scopes != null && r.Scopes.Any(scopeNames.Contains)));
    public Task<IEnumerable<ApiResource>> FindApiResourcesByNameAsync(IEnumerable<string> apiResourceNames) =>
        Task.FromResult(resources.ApiResources.Where(r => apiResourceNames.Contains(r.Name)));
    public Task<Resources> GetAllResourcesAsync() => Task.FromResult(resources);
}
