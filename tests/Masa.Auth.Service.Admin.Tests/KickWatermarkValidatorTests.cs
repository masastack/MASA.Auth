// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Service.Admin.Infrastructure.Auth;
using StackExchange.Redis;
using System.Reflection;
using System.Security.Claims;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 资源侧"每请求校验"（闸门 1）：JWT 验签成功后比对踢人水位线，被踢用户下一次 API 调用即 401。
/// 判据公式与 SSO 的 UserProfileService.IsActiveAsync 同源（Contracts 的 KickWatermark）；
/// fail-open（缺 claim / Redis 异常 / 读取超时放行）必须锚定——踢人是尽力语义，不能因水位线故障或变慢让 API 整体不可用；
/// 反过来，宿主漏注册 Redis 是配置错误，必须抛出而不是静默跳过。
/// </summary>
public class KickWatermarkValidatorTests
{
    // ---------------------------------------------------------------- 判据接续：ClaimsPrincipal → 判定输入

    [Fact]
    public void ReadKickClaims_extracts_sub_sid_auth_time()
    {
        var principal = Principal(("sub", "user-1"), ("sid", "sid-1"), ("auth_time", "1000"));

        var (sub, sid, authTime) = KickWatermarkValidator.ReadKickClaims(principal);

        Assert.Equal(("user-1", "sid-1", 1000L), (sub, sid, authTime));
    }

    [Fact]
    public void ReadKickClaims_missing_or_malformed_auth_time_is_null_not_zero()
    {
        // 缺 auth_time 必须 fail-open。若解析失败被当成 0，任何水位线都会把"登录于 epoch 0"的令牌误判为被踢
        var (sub1, _, authTime1) = KickWatermarkValidator.ReadKickClaims(Principal(("sub", "user-1"), ("auth_time", "not-a-number")));
        var (_, _, authTime2) = KickWatermarkValidator.ReadKickClaims(Principal(("sub", "user-1")));

        Assert.Equal("user-1", sub1);
        Assert.Null(authTime1);
        Assert.Null(authTime2);
    }

    [Fact]
    public void ReadKickClaims_sid_is_optional()
    {
        // 回填 sid 之前签发的令牌没有 sid：只有 sub 级水位线（踢全部）能命中，sid 级不能——精度降级而非误判
        var (_, sid, _) = KickWatermarkValidator.ReadKickClaims(Principal(("sub", "user-1"), ("auth_time", "1000")));

        Assert.Null(sid);
    }

    // ---------------------------------------------------------------- 水位线读取与判定

    [Fact]
    public async Task Kicked_token_is_detected_using_cluster_safe_single_key_reads()
    {
        var (mux, calls) = NewMux(seeds: Seeds(("online:kicked-at:sid:sid-1", 200_000)));

        var kicked = await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 100, NullLogger.Instance);

        Assert.True(kicked);
        var keys = calls.Select(read => Assert.IsType<RedisKey>(read.Args!.First()));
        Assert.Equal(new[]
        {
            OnlineUserConsts.KickedAtSessionKey("sid-1"),
            OnlineUserConsts.KickedAtSubjectKey("user-1")
        }, keys.Select(k => (string)k!).ToArray());
    }

    [Fact]
    public async Task Subject_watermark_kicks_every_session_of_the_user_even_without_a_sid_marker_or_a_sid()
    {
        // 踢全部只写 sub 级水位线：sid 级没有标记、甚至令牌没有 sid（回填 sid 之前签发的）也必须被踢
        var (mux, _) = NewMux(seeds: Seeds((OnlineUserConsts.KickedAtSubjectKey("user-1"), 200_000)));

        Assert.True(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 100, NullLogger.Instance));
        Assert.True(await KickWatermarkValidator.IsKickedAsync(mux, null, "user-1", 100, NullLogger.Instance));
        // 别的用户不受影响
        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-2", 100, NullLogger.Instance));
        // 水位线之后重新登录（同一秒起）：不被误伤，也不需要任何"重新绑定"
        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 200, NullLogger.Instance));
        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 300, NullLogger.Instance));
    }

    [Fact]
    public async Task Sid_and_subject_watermarks_are_compared_as_the_later_of_the_two()
    {
        var (mux, _) = NewMux(seeds: Seeds(
            (OnlineUserConsts.KickedAtSessionKey("sid-1"), 500_000),
            (OnlineUserConsts.KickedAtSubjectKey("user-1"), 200_000)));

        Assert.True(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 300, NullLogger.Instance)); // 只有 sid 级晚于登录
        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 600, NullLogger.Instance));
        Assert.True(await KickWatermarkValidator.IsKickedAsync(mux, "sid-2", "user-1", 100, NullLogger.Instance)); // 别的会话只受 sub 级影响
        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-2", "user-1", 300, NullLogger.Instance));
    }

    [Fact]
    public async Task App_session_is_kicked_by_its_own_sid_marker_without_comparing_time()
    {
        // App 会话（app: sid，每次登录唯一）上有 sid 级标记即被踢：不比较 auth_time，
        // 踢人同一秒内签发的凭证也拦得住（auth_time 只到秒，按时间比较会漏掉同一秒）
        var (mux, _) = NewMux(seeds: Seeds((OnlineUserConsts.KickedAtSessionKey("app:one"), 200_999)));
        Task<bool> Check(string sid, long authTime) => KickWatermarkValidator.IsKickedAsync(mux, sid, "user", authTime, NullLogger.Instance);

        Assert.True(await Check("app:one", 200));
        Assert.True(await Check("app:one", 999_999)); // 时间再晚也一样
        Assert.False(await Check("app:two", 200));    // 同一用户的其他登录不受影响
    }

    [Fact]
    public async Task Subject_watermark_only_covers_earlier_logins_even_for_app_sessions()
    {
        // sub 级水位线只按时间比较：早于它的登录失效，同一秒及之后重新登录的 App 会话不被误伤；
        // 它不能触发"有标记即被踢"的 App 会话规则，否则踢全部之后新登录的 App 会话会被立刻拦下
        var (mux, _) = NewMux(seeds: Seeds((OnlineUserConsts.KickedAtSubjectKey("user"), 200_999)));
        Task<bool> Check(string sid, long authTime) => KickWatermarkValidator.IsKickedAsync(mux, sid, "user", authTime, NullLogger.Instance);

        Assert.True(await Check("app:old", 199));
        Assert.True(await Check("browser", 199));
        Assert.False(await Check("app:new", 200));
        Assert.False(await Check("app:new", 201));
        Assert.False(await Check("browser", 201));
    }

    [Fact]
    public async Task Client_revocation_isolates_client_and_browser_even_for_same_second_login()
    {
        var (mux, _) = NewMux(seeds: Seeds((OnlineUserConsts.RevokedClientSessionKey("user", "browser", "a"), 200_000)));
        Task<bool> Check(string sid, string client) => KickWatermarkValidator.IsKickedAsync(mux, sid, "user", 200, NullLogger.Instance, client);
        Assert.True(await Check("browser", "a"));
        Assert.False(await Check("browser", "b"));
        Assert.False(await Check("new-browser", "a"));
    }

    [Fact]
    public async Task Missing_auth_time_still_checks_revocation()
    {
        var (mux, calls) = NewMux(throwOnRead: true); // 读即抛：没被触到才证明前置短路

        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", null, NullLogger.Instance));
        Assert.NotEmpty(calls);
    }

    [Fact]
    public async Task Redis_failure_fails_open()
    {
        var (mux, _) = NewMux(throwOnRead: true);

        Assert.False(await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 100, NullLogger.Instance));
    }

    [Fact]
    public async Task Redis_read_that_never_returns_fails_open_within_the_read_timeout()
    {
        // Redis 卡住（连接半开、主从切换）时 SE.Redis 的默认超时是 5 秒，热路径不能陪着等：
        // 读取超过 ReadTimeout 必须放行，而不是把每个 API 请求拖到数秒。
        // 外层 WaitAsync 只是让"没加上限"的回归以失败（而不是挂死）的形式暴露。
        var (mux, calls) = NewMux(hangOnRead: true);

        var kicked = await KickWatermarkValidator.IsKickedAsync(mux, "sid-1", "user-1", 100, NullLogger.Instance)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(kicked);
        Assert.Equal(2, calls.Count);
    }

    // ---------------------------------------------------------------- 接线：AddMixedBearerAuthentication 之后 OnTokenValidated 生效

    [Fact]
    public async Task Token_validated_event_rejects_a_kicked_principal()
    {
        var (mux, _) = NewMux(seeds: Seeds(("online:kicked-at:sub:user-1", 200_000)));
        var options = BuildJwtBearerOptions(mux);

        var context = NewContext(options, mux);
        context.Principal = Principal(("sub", "user-1"), ("auth_time", "100"));
        await options.Events.OnTokenValidated(context);

        Assert.NotNull(context.Result?.Failure); // → JwtBearer 输出 401
    }

    [Fact]
    public async Task Token_validated_event_accepts_a_principal_that_logged_in_after_the_kick()
    {
        var (mux, _) = NewMux(seeds: Seeds(("online:kicked-at:sub:user-1", 200_000)));
        var options = BuildJwtBearerOptions(mux);

        var context = NewContext(options, mux);
        context.Principal = Principal(("sub", "user-1"), ("auth_time", "300"));
        await options.Events.OnTokenValidated(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public async Task Token_validated_event_fails_open_without_auth_time()
    {
        var (mux, _) = NewMux(seeds: Seeds(("online:kicked-at:sub:user-1", 200_000)));
        var options = BuildJwtBearerOptions(mux);

        var context = NewContext(options, mux);
        context.Principal = Principal(("sub", "user-1"));
        await options.Events.OnTokenValidated(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public async Task Token_validated_event_surfaces_a_missing_redis_registration_instead_of_skipping_silently()
    {
        // 宿主漏注册 IConnectionMultiplexer 是配置错误：必须在第一次校验就抛出，
        // 否则踢人在该宿主上悄悄失效而没人知道（fail-open 只覆盖读取失败 / 超时）
        var options = BuildJwtBearerOptions(NewMux().Mux);

        var context = NewContext(options, mux: null);
        context.Principal = Principal(("sub", "user-1"), ("auth_time", "100"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => options.Events.OnTokenValidated(context));
    }

    // ---------------------------------------------------------------- 工具

    static ClaimsPrincipal Principal(params (string Type, string Value)[] claims)
        => new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    /// <summary>预置的键值（unix 毫秒），仅为让调用点写成 <c>Seeds((key, value), ...)</c>：元组字面量里的 int 会隐式转成 long。</summary>
    static (string Key, long Value)[] Seeds(params (string Key, long Value)[] seeds) => seeds;

    /// <summary>mux 桩：GetDatabase → IDatabase 桩；StringGetAsync 按键返回预置值（缺省 RedisValue.Null），或直接抛异常，
    /// 或返回永不完成的任务（模拟 Redis 卡住）。返回调用记录供断言（读取的键及其顺序、以及"fail-open 时不碰 Redis"）。</summary>
    static (IConnectionMultiplexer Mux, List<(MethodInfo Method, object?[]? Args)> Calls) NewMux(
        (string Key, long Value)[]? seeds = null, bool throwOnRead = false, bool hangOnRead = false)
    {
        var calls = new List<(MethodInfo Method, object?[]? Args)>();

        var database = StubProxy.Create<IDatabase>((method, args) =>
        {
            calls.Add((method, args));
            if (throwOnRead)
            {
                throw new InvalidOperationException("redis down");
            }

            if (hangOnRead)
            {
                return (true, new TaskCompletionSource<RedisValue>().Task);
            }

            var key = (string?)(RedisKey)args![0]!;
            var seeded = seeds?.Where(s => s.Key == key).Select(s => (long?)s.Value).FirstOrDefault();
            return (true, Task.FromResult(seeded is long value ? (RedisValue)value.ToString() : RedisValue.Null));
        });

        var mux = StubProxy.Create<IConnectionMultiplexer>((method, _) =>
            method.Name == nameof(IConnectionMultiplexer.GetDatabase) ? (true, database) : (false, null));

        return (mux, calls);
    }

    /// <summary>走真实的 AddMixedBearerAuthentication 注册（与生产同一条路径），再从 OptionsFactory 取出配置完成的 JwtBearerOptions。</summary>
    static JwtBearerOptions BuildJwtBearerOptions(IConnectionMultiplexer mux)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(mux);
        services.AddAuthentication()
            .AddMixedBearerAuthentication(
                "https://sso.test",
                new ConfigurationBuilder().Build(), // introspection 密钥未配置 → 只注册 jwt，行为同历史
                _ => { });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsFactory<JwtBearerOptions>>().Create(AuthSchemes.Jwt);
        Assert.NotNull(options.Events?.OnTokenValidated); // 接线必须由 AddMixedBearerAuthentication 完成，而不是留给调用方
        return options;
    }

    /// <summary>mux 为 null 表示宿主没注册 Redis（只有日志）。</summary>
    static TokenValidatedContext NewContext(JwtBearerOptions options, IConnectionMultiplexer? mux)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (mux != null)
        {
            services.AddSingleton(mux);
        }

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var scheme = new AuthenticationScheme(AuthSchemes.Jwt, AuthSchemes.Jwt, typeof(JwtBearerHandler));
        return new TokenValidatedContext(httpContext, scheme, options);
    }
}
