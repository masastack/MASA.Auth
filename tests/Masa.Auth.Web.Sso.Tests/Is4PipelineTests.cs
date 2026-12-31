// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4;
using IdentityServer4.Models;
using IdentityServer4.ResponseHandling;
using IdentityServer4.Services;
using IdentityServer4.Stores;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Controllers;
using Masa.Auth.Web.Sso.Infrastructure.Ldap;
using Masa.Auth.Web.Sso.Infrastructure.Oidc;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Auth.Web.Sso.Infrastructure.Services;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Masa.BuildingBlocks.StackSdks.Auth;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model;
using Masa.BuildingBlocks.StackSdks.Auth.Service;
using Masa.BuildingBlocks.StackSdks.Config;
using Masa.BuildingBlocks.StackSdks.Config.Consts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Collections.Specialized;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using ImpersonationConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.ImpersonationConsts;
using SdkGrantType = Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 内存 IS4 宿主上验证手工构造 validator 测不到的行为：client_secret 与 JWK 并存、省略 scope 时 offline_access 展开、
/// 生命周期上限、<c>act</c>/<c>amr</c> 的 JWT 形态，以及经 IS4 <c>ITokenValidator</c> 验签的 actor_token。
/// 经 <see cref="DefaultHttpContext"/> 走与 /connect/token 相同的认证→校验→签发链，不启 HTTP/DB/Redis。
/// </summary>
public class Is4PipelineTests
{
    const string Issuer = "https://sso.test";
    const string ClientSecret = "client-secret-value";
    static readonly Guid ActorId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid TargetId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // ---------------------------------------------------------------- 客户端认证

    [Fact]
    public async Task Client_registered_with_both_a_shared_secret_and_a_jwk_still_authenticates_by_shared_secret()
    {
        using var host = new Host();

        var result = await host.RequestAsync(host.AssertionForm("domainidentity"));

        Assert.True(result.Succeeded, result.Describe());
    }

    [Fact]
    public async Task Wrong_client_secret_is_rejected_before_the_grant_is_reached()
    {
        using var host = new Host();

        var result = await host.RequestAsync(host.AssertionForm("domainidentity", clientSecret: "not-the-secret"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_client", result.Error);
        Assert.Empty(host.Jti.Registrations);
    }

    [Fact]
    public async Task Request_without_client_credentials_is_rejected_before_the_grant_is_reached()
    {
        // validator 不再自查 client 是否为空，依赖 IS4 客户端认证
        using var host = new Host();
        var form = host.AssertionForm("domainidentity");
        form.Remove("client_id");
        form.Remove("client_secret");

        var result = await host.RequestAsync(form);

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_client", result.Error);
        Assert.Empty(host.Jti.Registrations);
    }

    [Fact]
    public async Task Public_client_cannot_use_the_assertion_grant()
    {
        using var host = new Host();

        var result = await host.RequestAsync(host.AssertionForm("public-assertion", clientSecret: null));

        Assert.False(result.Succeeded);
        Assert.Empty(host.Jti.Registrations);
    }

    [Fact]
    public async Task Client_not_registered_for_the_assertion_grant_is_rejected_by_the_framework_before_the_validator_runs()
    {
        // 两个扩展 grant 的 validator 不再自查 AllowedGrantTypes，依赖 IS4 在调用 validator 前拦截
        using var host = new Host();

        var result = await host.RequestAsync(host.AssertionForm("admin-ui"));

        Assert.False(result.Succeeded);
        Assert.Equal("unsupported_grant_type", result.Error);
        Assert.Empty(host.Jti.Registrations);
    }

    [Fact]
    public async Task Client_not_registered_for_token_exchange_is_rejected_by_the_framework_before_the_validator_runs()
    {
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();
        var form = host.ExchangeForm(actorToken, scope: "openid api1");
        form["client_id"] = "domainidentity";

        var result = await host.RequestAsync(form);

        Assert.False(result.Succeeded);
        Assert.Equal("unsupported_grant_type", result.Error);
    }

    // ---------------------------------------------------------------- jwt-bearer 断言

    [Fact]
    public async Task Assertion_grant_issues_a_jwt_with_a_single_wia_amr_and_the_domain_name()
    {
        using var host = new Host();

        var result = await host.RequestAsync(host.AssertionForm("domainidentity", scope: "openid profile api1"));

        Assert.True(result.Succeeded, result.Describe());
        var payload = Payload(result.AccessToken!);
        Assert.Equal(ActorId.ToString(), payload.GetProperty("sub").GetString());
        Assert.Equal("mayue", payload.GetProperty(IdentityClaimConsts.DOMAIN_NAME).GetString());

        // UserProfileService 会重复 Subject claims，amr 依赖 IS4 去重，否则会成 ["wia","wia"]
        Assert.Equal(new[] { "wia" }, Amr(payload));
    }

    [Fact]
    public async Task Assertion_grant_without_scope_on_an_offline_access_client_issues_a_refresh_token()
    {
        // 省略 scope 时 IS4 展开全部 scope（含 offline_access），断言通道不拦 refresh_token
        using var host = new Host(jwtClientOfflineAccess: true);

        var result = await host.RequestAsync(host.AssertionForm("domainidentity", scope: null));

        Assert.True(result.Succeeded, result.Describe());
        Assert.False(string.IsNullOrEmpty(result.RefreshToken));
    }

    [Fact]
    public async Task Assertion_grant_on_a_client_without_offline_access_never_issues_a_refresh_token()
    {
        using var host = new Host(jwtClientOfflineAccess: false);

        var result = await host.RequestAsync(host.AssertionForm("domainidentity", scope: null));

        Assert.True(result.Succeeded, result.Describe());
        Assert.True(string.IsNullOrEmpty(result.RefreshToken));
    }

    [Fact]
    public async Task Token_only_login_persists_the_assigned_app_session_id_on_the_refresh_token()
    {
        // 单活 App 会话策略（RefreshTokenGrantFilters.StaleAppSessions）按 SessionId 的 "app:" 前缀识别旧登录：
        // 自定义验证器里赋的 ValidatedRequest.SessionId 必须真的经 IS4 落到 refresh_token 行上，否则策略静默失效。
        using var host = new Host(jwtClientOfflineAccess: true);

        var result = await host.RequestAsync(host.AssertionForm("domainidentity", scope: null));

        Assert.True(result.Succeeded, result.Describe());
        var stored = await host.FindRefreshTokenAsync(result.RefreshToken!);
        Assert.NotNull(stored);
        Assert.StartsWith(
            Masa.Auth.Contracts.Admin.Infrastructure.Constants.OnlineUserConsts.AppSessionPrefix, stored.SessionId);
        // 令牌里的 sid claim 与落库行同值：踢人水位线、在线列表分组都依赖二者一致
        Assert.Equal(stored.SessionId, new JsonWebToken(result.AccessToken!).GetClaim("sid").Value);
    }

    // ---------------------------------------------------------------- token-exchange 模拟

    [Fact]
    public async Task Impersonation_token_carries_act_as_a_json_object_a_single_amr_and_a_capped_lifetime()
    {
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();

        // validator 须把客户端 3600s 收紧到 900s 并写入 exp
        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid profile api1"));

        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(900, result.AccessTokenLifetime);

        var payload = Payload(result.AccessToken!);
        Assert.Equal(TargetId.ToString(), payload.GetProperty("sub").GetString());
        Assert.Equal(900, payload.GetProperty("exp").GetInt64() - payload.GetProperty("nbf").GetInt64());

        // act 须为 JSON 对象（RFC 8693），非转义字符串
        var act = payload.GetProperty("act");
        Assert.True(act.ValueKind == JsonValueKind.Object, payload.GetRawText());
        Assert.Equal(ActorId.ToString(), act.GetProperty("sub").GetString());

        Assert.Equal(new[] { "impersonation" }, Amr(payload));

        Assert.True(string.IsNullOrEmpty(result.RefreshToken));
    }

    [Fact]
    public async Task Impersonation_token_carries_the_target_user_name_and_roles_in_the_final_jwt()
    {
        // 接收端按 JWT 渲染 UI 身份：经 IS4 + UserProfileService 之后，userName / roles 必须真的出现在 access_token 里，
        // 且是「目标」的（桩里目标 DisplayName=target，actor=mayue），形态与正常登录一致（roles 为 JSON 数组字符串）
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid profile api1"));

        Assert.True(result.Succeeded, result.Describe());
        var payload = Payload(result.AccessToken!);
        Assert.Equal("target", payload.GetProperty(IdentityClaimConsts.USER_NAME).GetString());
        Assert.Equal("[]", payload.GetProperty(IdentityClaimConsts.ROLES).GetString());
    }

    [Fact]
    public async Task Impersonation_without_scope_on_an_offline_access_client_is_rejected_by_the_default_scope_expansion()
    {
        // 省略 scope 展开 offline_access 时模拟禁止逻辑会触发；应关 AllowOfflineAccess 或显式传 scope
        using var host = new Host(impersonatorOfflineAccess: true);
        var actorToken = await host.LoginAsActorAsync();

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: null));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task Impersonation_with_an_explicit_scope_succeeds_even_if_the_client_allows_offline_access()
    {
        using var host = new Host(impersonatorOfflineAccess: true);
        var actorToken = await host.LoginAsActorAsync();

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid api1"));

        Assert.True(result.Succeeded, result.Describe());
        Assert.True(string.IsNullOrEmpty(result.RefreshToken));
    }

    [Fact]
    public async Task Impersonation_without_scope_on_a_client_without_offline_access_succeeds()
    {
        using var host = new Host(impersonatorOfflineAccess: false);
        var actorToken = await host.LoginAsActorAsync();

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: null));

        Assert.True(result.Succeeded, result.Describe());
        Assert.Equal(900, result.AccessTokenLifetime);
    }

    [Fact]
    public async Task Actor_token_obtained_through_the_assertion_grant_is_rejected_by_its_wia_amr()
    {
        // 断言签出的 amr=wia 不能作为模拟的 actor_token（真实验签链路）
        using var host = new Host();
        var assertionToken = await host.RequestAsync(host.AssertionForm("domainidentity", scope: "openid profile api1"));
        Assert.True(assertionToken.Succeeded, assertionToken.Describe());

        var result = await host.RequestAsync(host.ExchangeForm(assertionToken.AccessToken!, scope: "openid api1"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task Garbage_actor_token_is_rejected()
    {
        using var host = new Host();

        var result = await host.RequestAsync(host.ExchangeForm("not-a-token", scope: "openid api1"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task Actor_token_signed_by_a_foreign_key_is_rejected()
    {
        // 异宿主密钥签出的合法 token 应被拒
        using var foreign = new Host();
        var foreignToken = await foreign.LoginAsActorAsync();
        using var host = new Host();

        var result = await host.RequestAsync(host.ExchangeForm(foreignToken, scope: "openid api1"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    // ---------------------------------------------------------------- 踢人水位线（IsActiveAsync 钩子 + /session/status 探测心跳）

    static long NowMs(TimeSpan offset) => DateTimeOffset.UtcNow.Add(offset).ToUnixTimeMilliseconds();

    [Fact]
    public async Task Access_token_issued_before_the_users_kick_is_rejected_as_invalid_token()
    {
        using var host = new Host();
        var token = await host.LoginAsActorAsync();
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var result = await host.ValidateAccessTokenAsync(token);

        Assert.True(result.IsError);
        Assert.Equal("invalid_token", result.Error);
    }

    [Fact]
    public async Task Access_token_issued_after_the_kick_is_accepted_so_a_relogin_does_not_loop()
    {
        // 水位线 TTL 30 天：被踢后重新登录得到的令牌 auth_time 晚于水位线，必须通过，否则用户重登后会被反复判成被踢
        using var host = new Host();
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromHours(-1));
        var token = await host.LoginAsActorAsync();

        var result = await host.ValidateAccessTokenAsync(token);

        Assert.False(result.IsError, result.Error);
    }

    [Fact]
    public async Task Refresh_token_issued_before_a_full_kick_is_rejected_at_the_token_endpoint_and_refreshing_keeps_the_login_time()
    {
        // 踢全部只写 sub 级水位线，令牌端点用 refresh_token 里存的 auth_time 与它比较：
        // 续期不会刷新 auth_time（新令牌仍是原登录时刻），所以踢人之前续期出的令牌与 refresh_token 一并失效
        using var host = new Host(jwtClientOfflineAccess: true);
        var login = await host.RequestAsync(host.AssertionForm("domainidentity", scope: null));
        Assert.True(login.Succeeded, login.Describe());
        var refreshed = await host.RequestAsync(host.RefreshForm("domainidentity", login.RefreshToken!));
        Assert.True(refreshed.Succeeded, refreshed.Describe());
        Assert.Equal(
            Payload(login.AccessToken!).GetProperty("auth_time").GetInt64(),
            Payload(refreshed.AccessToken!).GetProperty("auth_time").GetInt64());

        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        Assert.True((await host.ValidateAccessTokenAsync(refreshed.AccessToken!)).IsError);
        var afterKick = await host.RequestAsync(host.RefreshForm("domainidentity", refreshed.RefreshToken!));
        Assert.False(afterKick.Succeeded);
        Assert.Equal("invalid_grant", afterKick.Error);
    }

    [Fact]
    public async Task Login_after_an_earlier_kick_can_use_and_refresh_its_tokens_without_any_rebinding()
    {
        // 水位线 30 天 TTL 内一直在：被踢后重新登录的凭证（auth_time 晚于水位线）必须能用、能续期，
        // 登录路径上没有"绑定当前登录态"这一步，签出的令牌里也没有任何额外的登录态 claim
        using var host = new Host(jwtClientOfflineAccess: true);
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromHours(-1));

        var login = await host.RequestAsync(host.AssertionForm("domainidentity", scope: null));
        Assert.True(login.Succeeded, login.Describe());
        Assert.False(Payload(login.AccessToken!).TryGetProperty("masa_login_generation", out _));
        Assert.False((await host.ValidateAccessTokenAsync(login.AccessToken!)).IsError);

        var refreshed = await host.RequestAsync(host.RefreshForm("domainidentity", login.RefreshToken!));
        Assert.True(refreshed.Succeeded, refreshed.Describe());
        Assert.False((await host.ValidateAccessTokenAsync(refreshed.AccessToken!)).IsError);
    }

    [Fact]
    public async Task Kick_of_another_user_does_not_affect_the_token()
    {
        using var host = new Host();
        var token = await host.LoginAsActorAsync();
        host.Kick.BySubject[TargetId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var result = await host.ValidateAccessTokenAsync(token);

        Assert.False(result.IsError, result.Error);
    }

    [Fact]
    public async Task Token_validation_fails_open_when_the_watermark_store_is_unavailable()
    {
        using var host = new Host();
        var token = await host.LoginAsActorAsync();
        host.Kick.Throw = true;

        var result = await host.ValidateAccessTokenAsync(token);

        Assert.False(result.IsError, result.Error);
    }

    [Fact]
    public async Task Kicked_actor_token_can_no_longer_start_an_impersonation()
    {
        // TokenExchangeGrantValidator 用 ITokenValidator 校验 actor_token，接入钩子后被踢的管理员不能再靠旧 AT 发起模拟
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid api1"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_grant", result.Error);
    }

    [Fact]
    public async Task Impersonation_token_carries_an_auth_time_claim_stamped_at_the_exchange()
    {
        // 踢人水位线靠令牌的 auth_time 判定：IS4 的 GrantValidationResult 写入"当前时刻"，token-exchange 签出的
        // 模拟令牌同样带它（值是兑换时刻）。若缺失，KickWatermark.IsKicked 对模拟令牌会恒为 fail-open（缺 auth_time 无法判定）
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var result = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid api1"));

        Assert.True(result.Succeeded, result.Describe());
        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var authTime = Payload(result.AccessToken!).GetProperty("auth_time").GetInt64();
        Assert.InRange(authTime, before, after);
    }

    [Fact]
    public async Task Impersonation_token_is_rejected_once_the_impersonated_user_is_kicked()
    {
        // 模拟令牌的 sub 是被模拟用户、auth_time 是兑换时刻：Admin 踢该用户（水位线晚于兑换时刻）后，
        // 经 IS4 校验的路径（userinfo / introspection）上这个模拟会话同样被切断
        using var host = new Host();
        var actorToken = await host.LoginAsActorAsync();
        var exchange = await host.RequestAsync(host.ExchangeForm(actorToken, scope: "openid api1"));
        Assert.True(exchange.Succeeded, exchange.Describe());
        var valid = await host.ValidateAccessTokenAsync(exchange.AccessToken!);
        Assert.False(valid.IsError, valid.Error);
        host.Kick.BySubject[TargetId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var result = await host.ValidateAccessTokenAsync(exchange.AccessToken!);

        Assert.True(result.IsError);
        Assert.Equal("invalid_token", result.Error);
    }

    [Fact]
    public async Task Userinfo_rejects_the_token_of_a_kicked_session()
    {
        // userinfo 仍然是"被踢判定"的事实来源链路之一（introspection / actor_token 校验同链）：
        // 钩子命中水位线时，真实 IUserInfoRequestValidator 判 invalid_token
        using var host = new Host();
        var token = await host.LoginAsActorAsync();
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var result = await host.ValidateUserInfoAsync(token);

        Assert.True(result.IsError);
        Assert.Equal("invalid_token", result.Error);
    }

    [Fact]
    public async Task Session_status_reports_active_for_a_valid_token_and_forbids_caching()
    {
        // 探测心跳端点：与 userinfo 同一个 IsActiveAsync 钩子，但零 Admin 调用（见 controller 注释）
        using var host = new Host();
        var token = await host.LoginAsActorAsync();

        var (status, json, cacheControl) = await host.SessionStatusAsync($"Bearer {token}");

        Assert.Equal(200, status);
        Assert.Equal("""{"active":true}""", json);
        Assert.Equal("no-store", cacheControl);
    }

    [Fact]
    public async Task Session_status_reports_inactive_with_invalid_token_for_a_kicked_session()
    {
        using var host = new Host();
        var token = await host.LoginAsActorAsync();
        host.Kick.BySubject[ActorId.ToString()] = NowMs(TimeSpan.FromMinutes(1));

        var (status, json, _) = await host.SessionStatusAsync($"Bearer {token}");

        // 不用 401：跨域脚本要能读到响应体
        Assert.Equal(200, status);
        Assert.Equal("""{"active":false,"error":"invalid_token"}""", json);
    }

    [Fact]
    public async Task Session_status_reports_inactive_for_a_garbage_token()
    {
        using var host = new Host();

        var (status, json, _) = await host.SessionStatusAsync("Bearer not-a-token");

        Assert.Equal(200, status);
        Assert.Equal("""{"active":false,"error":"invalid_token"}""", json);
    }

    [Fact]
    public async Task Session_status_without_a_bearer_header_is_a_bad_request()
    {
        using var host = new Host();

        var (status, json, _) = await host.SessionStatusAsync(null);

        Assert.Equal(400, status);
        Assert.Equal("""{"active":false,"error":"invalid_request"}""", json);
    }

    [Fact]
    public async Task Session_status_reports_expired_token_for_an_expired_access_token()
    {
        // 锚定 IS4 对"已过期 AT"的错误码——文档承诺 expired_token（前端据此区分"过期（忽略）"与"被踢（登出）"），
        // IS4 源码：TokenValidator 捕获 SecurityTokenExpiredException → ExpiredToken。
        // 注意 IS4 的 TokenValidationParameters 未设置 ClockSkew（默认 5 分钟）：刚过期的令牌在 5 分钟内仍判 active，
        // 因此这里用负寿命签发（exp 在 1 小时前，超出 skew 窗口）而不是等真实过期。
        // 若 IS4 行为变化导致本断言失败，须同步修订 docs/sso-online-user-kick.md 第 3 节的响应表与前端约定，不能只改测试。
        using var host = new Host();
        var token = host.IssueExpiredJwt();

        var (status, json, _) = await host.SessionStatusAsync($"Bearer {token}");

        Assert.Equal(200, status);
        Assert.Equal("""{"active":false,"error":"expired_token"}""", json);
    }

    [Theory]
    [InlineData("Bearer abc", "abc")]
    [InlineData("bearer abc", "abc")]
    [InlineData("Bearer   abc  ", "abc")]
    [InlineData("Basic abc", null)]
    [InlineData("Bearer ", null)]
    [InlineData("Bearer", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Bearer_token_is_extracted_from_the_authorization_header(string? header, string? expected)
        => Assert.Equal(expected, SessionStatusController.ExtractBearerToken(header));

    [Fact]
    public void Session_status_route_is_the_cross_repo_contract_literal()
    {
        // 与 Stack.Components 的 SessionRevocationWatcher.SessionStatusPath 是同一个字面量，改路径必须两个仓库一起改。
        // 不一致时探测拿到 404 被当作"未知"放行——不报错，只是被踢的空闲页签永远不会被探测带走（见 docs/sso-online-user-kick.md 第 3 节）
        var route = typeof(SessionStatusController)
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RouteAttribute), inherit: false)
            .Cast<Microsoft.AspNetCore.Mvc.RouteAttribute>()
            .Single();

        Assert.Equal("/session/status", route.Template);
        Assert.Equal("/session/status", SessionStatusController.Path);
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>amr 在 IS4 签发的 JWT 里是数组；兼容单值字符串写法，便于断言"恰好一个值"。</summary>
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

    sealed record TokenResult(
        bool Succeeded, string? Error, string? Description, string? AccessToken, string? RefreshToken, int AccessTokenLifetime)
    {
        public string Describe() => $"{Error}: {Description}";
    }

    /// <summary>内存 IS4 宿主；桩只替换进程外 I/O，不替换管线组件与 validator。</summary>
    sealed class Host : IDisposable
    {
        readonly ServiceProvider _provider;
        readonly RSA _callerKey = RSA.Create(2048);
        readonly HttpContextAccessor _accessor = new();

        public StubJti Jti { get; } = new();

        /// <summary>踢人水位线桩：生产里是 Redis，这里按 sub / sid 存"踢人时刻（unix 毫秒）"。</summary>
        public StubKickWatermark Kick { get; } = new();

        public Host(bool jwtClientOfflineAccess = false, bool impersonatorOfflineAccess = false)
        {
            var publicJwk = JsonSerializer.Serialize(JsonWebKeyConverter.ConvertFromRSASecurityKey(
                new RsaSecurityKey(_callerKey.ExportParameters(false)) { KeyId = "domainidentity-k1" }));

            Client NewClient(string id, string grantType, bool offline, bool requireSecret = true, params Secret[] extraSecrets)
            {
                var client = new Client
                {
                    ClientId = id,
                    AllowedGrantTypes = new[] { grantType },
                    AllowedScopes = { "openid", "profile", "api1" },
                    AllowOfflineAccess = offline,
                    AccessTokenLifetime = 3600,
                    RequireClientSecret = requireSecret
                };
                if (requireSecret)
                {
                    client.ClientSecrets.Add(new Secret(ClientSecret.Sha256()));
                }

                foreach (var secret in extraSecrets)
                {
                    client.ClientSecrets.Add(secret);
                }

                return client;
            }

            var clients = new[]
            {
                // SharedSecret + JWK 并存（域身份客户端形态）
                NewClient("domainidentity", SdkGrantType.JWT_BEARER, jwtClientOfflineAccess, true,
                    new Secret { Type = IdentityServerConstants.SecretTypes.JsonWebKey, Value = publicJwk }),
                NewClient("public-assertion", SdkGrantType.JWT_BEARER, false, requireSecret: false,
                    new Secret { Type = IdentityServerConstants.SecretTypes.JsonWebKey, Value = publicJwk }),
                NewClient("admin-ui", "test_login", false),
                NewClient("impersonator", SdkGrantType.TOKEN_EXCHANGE, impersonatorOfflineAccess)
            };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthentication();
            services.AddSingleton<IHttpContextAccessor>(_accessor);
            var authClient = BuildAuthClient();
            services.AddSingleton(authClient);
            services.AddSingleton<DomainAccountResolver>(new StubResolver());
            services.AddSingleton<JtiReplayCache>(Jti);
            services.AddSingleton<ActorPermissionClient>(new StubActorPermission(authClient));
            services.AddSingleton<IMasaStackConfig>(StubMasaStackConfig.WithSsoDomain(Issuer));
            services.AddSingleton<IKickWatermarkReader>(Kick);
            // The in-memory host does not use EF consumed-row pruning.
            services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Agents.IAgentCatalogClient>(new NoopAgentCatalog());
            services.AddTransient<Masa.Auth.Web.Sso.Infrastructure.Agents.AgentOBOExchangeSupport>();
            services.AddTransient<ICustomTokenRequestValidator>(sp => new CustomTokenRequestValidator(null!,
                NullLogger<CustomTokenRequestValidator>.Instance, sp.GetRequiredService<IKickWatermarkReader>(),
                sp.GetRequiredService<Masa.Auth.Web.Sso.Infrastructure.Agents.IAgentCatalogClient>(),
                sp.GetRequiredService<IdentityServer4.Stores.IResourceStore>(),
                sp.GetRequiredService<IHttpContextAccessor>(),
                new StubMcpResourceCatalog()));

            services.AddSingleton<Masa.Auth.Web.Sso.Infrastructure.Mcp.IMcpResourceCatalog>(new StubMcpResourceCatalog());

            services.AddIdentityServer(options => options.IssuerUri = Issuer)
                .AddInMemoryIdentityResources(new IdentityResource[] { new IdentityResources.OpenId(), new IdentityResources.Profile() })
                .AddInMemoryApiScopes(new[] { new ApiScope("api1") })
                .AddInMemoryClients(clients)
                // 与生产一致：ProfileService 会重复发 Subject claims
                .AddProfileService<UserProfileService>()
                .AddDeveloperSigningCredential(persistKey: false)
                .AddExtensionGrantValidator<TestLoginGrantValidator>()
                .AddExtensionGrantValidator<JwtBearerAssertionGrantValidator>()
                .AddExtensionGrantValidator<TokenExchangeGrantValidator>();
            services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(TestRedis.Create());

            // 与 Program.cs 一致：避免 JSON claim（act）写成嵌套数组
            services.Replace(ServiceDescriptor.Transient<ITokenCreationService, JsonClaimTokenCreationService>());

            _provider = services.BuildServiceProvider();
        }

        public Dictionary<string, string?> AssertionForm(
            string clientId, string? clientSecret = ClientSecret, string? scope = "openid profile api1")
        {
            var form = new Dictionary<string, string?>
            {
                ["grant_type"] = SdkGrantType.JWT_BEARER,
                ["client_id"] = clientId,
                ["assertion"] = CreateAssertion(clientId)
            };
            if (clientSecret is not null)
            {
                form["client_secret"] = clientSecret;
            }

            if (scope is not null)
            {
                form["scope"] = scope;
            }

            return form;
        }

        public Dictionary<string, string?> ExchangeForm(string actorToken, string? scope)
        {
            var form = new Dictionary<string, string?>
            {
                ["grant_type"] = SdkGrantType.TOKEN_EXCHANGE,
                ["client_id"] = "impersonator",
                ["client_secret"] = ClientSecret,
                ["actor_token"] = actorToken,
                ["actor_token_type"] = IdentityModel.OidcConstants.TokenTypeIdentifiers.AccessToken,
                ["subject_token"] = TargetId.ToString(),
                ["subject_token_type"] = ImpersonationConsts.SubjectTokenTypeUserId
            };
            if (scope is not null)
            {
                form["scope"] = scope;
            }

            return form;
        }

        public Dictionary<string, string?> RefreshForm(string clientId, string refreshToken) => new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["client_secret"] = ClientSecret,
            ["refresh_token"] = refreshToken
        };

        /// <summary>经真实管线以"密码登录"（amr=pwd）为管理员签出 access token，作为 actor_token 使用。</summary>
        public async Task<string> LoginAsActorAsync()
        {
            var result = await RequestAsync(new Dictionary<string, string?>
            {
                ["grant_type"] = "test_login",
                ["client_id"] = "admin-ui",
                ["client_secret"] = ClientSecret,
                ["scope"] = "openid profile api1"
            });
            Assert.True(result.Succeeded, result.Describe());
            return result.AccessToken!;
        }

        /// <summary>按句柄从 IS4 的 refresh_token 存储取回落库的令牌（内存宿主里是 InMemoryRefreshTokenStore）。</summary>
        public async Task<IdentityServer4.Models.RefreshToken?> FindRefreshTokenAsync(string handle)
        {
            using var scope = _provider.CreateScope();
            _accessor.HttpContext = NewHttpContext(scope.ServiceProvider);
            return await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>().GetRefreshTokenAsync(handle);
        }

        /// <summary>经 IS4 <c>ITokenValidator</c>（验签 → IsActiveAsync 钩子）校验访问令牌，与 /connect/userinfo 同一条链。</summary>
        public async Task<IdentityServer4.Validation.TokenValidationResult> ValidateAccessTokenAsync(string token)
        {
            using var scope = _provider.CreateScope();
            _accessor.HttpContext = NewHttpContext(scope.ServiceProvider);
            return await scope.ServiceProvider.GetRequiredService<ITokenValidator>().ValidateAccessTokenAsync(token);
        }

        /// <summary>经真实 <c>/connect/userinfo</c> 校验链（<c>IUserInfoRequestValidator</c> → <c>ITokenValidator</c> → IsActiveAsync 钩子）。</summary>
        public async Task<IdentityServer4.Validation.UserInfoRequestValidationResult> ValidateUserInfoAsync(string token)
        {
            using var scope = _provider.CreateScope();
            _accessor.HttpContext = NewHttpContext(scope.ServiceProvider);
            return await scope.ServiceProvider.GetRequiredService<IUserInfoRequestValidator>().ValidateRequestAsync(token);
        }

        /// <summary>
        /// 用 IS4 的真实签名凭据手工签发一个 <c>exp</c> 在过去的访问令牌（结构与真实 AT 一致：iss / aud={issuer}/resources /
        /// client_id / sub / auth_time / scope），供"过期令牌"用例——真实等待过期不可行
        /// （IS4 的 TokenValidationParameters 未设置 ClockSkew，默认 5 分钟内仍判 active；
        /// IdentityServerTools 又不接受负寿命，exp 早于 nbf 会抛 IDX12401）。
        /// </summary>
        public string IssueExpiredJwt()
        {
            using var scope = _provider.CreateScope();
            _accessor.HttpContext = NewHttpContext(scope.ServiceProvider);
            var credentials = scope.ServiceProvider
                .GetRequiredService<IdentityServer4.Services.IKeyMaterialService>()
                .GetSigningCredentialsAsync().GetAwaiter().GetResult();

            var now = DateTime.UtcNow;
            var handler = new JsonWebTokenHandler();
            return handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = $"{Issuer}/resources",
                IssuedAt = now.AddHours(-2),
                NotBefore = now.AddHours(-2),
                Expires = now.AddHours(-1), // 1 小时前过期，远超 5 分钟 ClockSkew
                SigningCredentials = credentials,
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = ActorId.ToString(),
                    ["client_id"] = "admin-ui",
                    ["auth_time"] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
                    ["scope"] = "openid",
                }
            });
        }

        /// <summary>直接调用 <see cref="SessionStatusController"/>；返回状态码、响应体 JSON 与 Cache-Control。</summary>
        public async Task<(int Status, string Json, string? CacheControl)> SessionStatusAsync(string? authorization)
        {
            using var scope = _provider.CreateScope();
            var context = NewHttpContext(scope.ServiceProvider);
            if (authorization is not null)
            {
                context.Request.Headers.Authorization = authorization;
            }

            _accessor.HttpContext = context;
            var controller = new SessionStatusController(scope.ServiceProvider.GetRequiredService<ITokenValidator>())
            {
                ControllerContext = new ControllerContext { HttpContext = context }
            };

            var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Get());
            return (
                result.StatusCode ?? 200,
                JsonSerializer.Serialize(result.Value),
                context.Response.Headers.CacheControl.ToString());
        }

        static HttpContext NewHttpContext(IServiceProvider services)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("sso.test");
            return context;
        }

        string CreateAssertion(string clientId)
        {
            var now = DateTime.UtcNow;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = clientId,
                Audience = $"{Issuer}/connect/token",
                Subject = new ClaimsIdentity(new[] { new Claim("sub", "LONSID\\mayue") }),
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddSeconds(60),
                Claims = new Dictionary<string, object> { ["jti"] = Guid.NewGuid().ToString("N") },
                SigningCredentials = new SigningCredentials(
                    new RsaSecurityKey(_callerKey) { KeyId = "domainidentity-k1" },
                    SecurityAlgorithms.RsaSha256)
            });
        }

        /// <summary>与 /connect/token 端点同一条链：客户端认证 → 请求校验 → 响应生成。</summary>
        public async Task<TokenResult> RequestAsync(Dictionary<string, string?> form)
        {
            using var scope = _provider.CreateScope();
            var services = scope.ServiceProvider;

            // IS4 扩展方法从 HttpContext.RequestServices 取依赖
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
                // IS4 4.x 仅置 IsError，invalid_client 由端点补全
                return new TokenResult(false, clientResult.Error ?? "invalid_client", clientResult.ErrorDescription, null, null, 0);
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
                return new TokenResult(false, validation.Error, validation.ErrorDescription, null, null, 0);
            }

            var response = await services.GetRequiredService<ITokenResponseGenerator>().ProcessAsync(validation);
            return new TokenResult(true, null, null, response.AccessToken, response.RefreshToken, response.AccessTokenLifetime);
        }

        IAuthClient BuildAuthClient() => DispatchProxy.Create<IAuthClient, AuthClientProxy>();

        public void Dispose()
        {
            _provider.Dispose();
            _callerKey.Dispose();
        }
    }

    sealed class TestLoginGrantValidator : IExtensionGrantValidator
    {
        public string GrantType => "test_login";

        public Task ValidateAsync(ExtensionGrantValidationContext context)
        {
            // test_login：amr=pwd，与断言 wia 区分
            context.Result = new GrantValidationResult(ActorId.ToString(), "pwd");
            return Task.CompletedTask;
        }
    }

    /// <summary>与 <see cref="SsoKickWatermark.GetKickedAtMsAsync"/> 同语义：sid / sub 两个水位线取较晚者。</summary>
    sealed class StubKickWatermark : IKickWatermarkReader
    {
        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => Task.FromResult(false);
        public Dictionary<string, long> BySubject { get; } = new();

        public Dictionary<string, long> BySession { get; } = new();

        public bool Throw { get; set; }

        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        {
            if (Throw)
            {
                throw new InvalidOperationException("redis down");
            }

            long? latest = null;
            if (sid != null && BySession.TryGetValue(sid, out var bySid))
            {
                latest = bySid;
            }

            if (sub != null && BySubject.TryGetValue(sub, out var bySub) && (latest == null || bySub > latest))
            {
                latest = bySub;
            }

            return Task.FromResult(latest);
        }
    }

    sealed class StubJti : JtiReplayCache
    {
        public StubJti() : base(null!, NullLogger<JtiReplayCache>.Instance) { }

        public List<string> Registrations { get; } = new();

        public override Task<bool> TryRegisterAsync(string clientId, string jti, DateTime expiresUtc, TimeSpan clockSkew = default)
        {
            Registrations.Add(jti);
            return Task.FromResult(true);
        }
    }

    sealed class StubResolver : DomainAccountResolver
    {
        public StubResolver() : base(null!, null!, null!, NullLogger<DomainAccountResolver>.Instance) { }

        public override Task<ResolvedAccount?> ResolveAsync(string account)
            => Task.FromResult<ResolvedAccount?>(new ResolvedAccount("mayue", "ad-guid-1", IsDisabled: false));
    }

    /// <summary>只替换权限查询；用户查询走真实 <c>GetUserAsync</c>，落到宿主里的 <see cref="IAuthClient"/> 桩。</summary>
    sealed class StubActorPermission : ActorPermissionClient
    {
        public StubActorPermission(IAuthClient authClient)
            : base(authClient, null!, null!, new Masa.Contrib.StackSdks.Caller.TokenProvider(), NullLogger<ActorPermissionClient>.Instance) { }

        public override Task<bool> IsAuthorizedAsync(Guid userId, string permissionCode) => Task.FromResult(true);
    }

    class AuthClientProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_UserService")
            {
                return DispatchProxy.Create<IUserService, UserServiceProxy>();
            }

            // 非本测试范围的 Admin 调用；BaseGrantValidator 会忽略失败
            throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}");
        }
    }

    class UserServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IUserService.GetThirdPartyUserAsync):
                    // AD 账号映射到 ActorId
                    return Task.FromResult<UserModel?>(User(ActorId, "mayue"));

                case nameof(IUserService.GetDetailAsync):
                    var id = (Guid)args![0]!;
                    return Task.FromResult<UserModel?>(User(id, id == ActorId ? "mayue" : "target"));

                case nameof(IUserService.GetClaimValuesAsync):
                    // 无自定义 claim
                    return EmptyTask(targetMethod);
            }

            throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}");
        }

        /// <summary>返回 <c>Task&lt;T&gt;</c> 的空实例（T 取方法的实际返回类型，避免测试与 SDK 的集合类型耦合）。</summary>
        static object EmptyTask(MethodInfo method)
        {
            var resultType = method.ReturnType.GetGenericArguments()[0];
            var empty = Activator.CreateInstance(resultType)!;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, new[] { empty })!;
        }

        static UserModel User(Guid id, string account) => new()
        {
            Id = id,
            Account = account,
            DisplayName = account,
            Enabled = true
        };
    }
}
