// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IdentityServer4.EntityFramework.DbContexts;
using IdentityServer4.EntityFramework.Options;
using IdentityServer4.Models;
using IdentityServer4.Validation;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Validations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
// Masa 的 OpenIdConnect.Domain 包在全局命名空间里有同名的 PersistedGrant 实体，IS4.Models 里也有，
// 裸写 PersistedGrant 会绑错——测试里一律用别名固定为 IS4 EF 的实体（PersistedGrantDbContext 模型里的那个）
using GrantEntity = IdentityServer4.EntityFramework.Entities.PersistedGrant;

namespace Masa.Auth.EntityFrameworkCore.Tests;

/// <summary>
/// SSO <see cref="CustomTokenRequestValidator"/> 里两处 grant 清理的运行时行为，直接对真实的
/// IS4 <see cref="PersistedGrantDbContext"/>（SQLite）执行：
/// - 新登录（password 等）：单活 App 会话——清掉同 (SubjectId, ClientId) 上次登录的整条 App 续期链；
/// - refresh：修剪同一续期链里更早的已消费行，保留存活行。
/// 另有 refresh 请求的 sid 回填（<c>BackfillSessionIdOnRefresh</c>）：不碰库，直接断言请求对象上的 SessionId。
///
/// 为什么必须跑真实上下文：此前单活清理写的是 <c>Set&lt;PersistedGrant&gt;()</c>，在 SSO 里裸写
/// <c>PersistedGrant</c> 会绑到 Masa 包全局命名空间里的同名实体（它只映射在 Admin 的 AuthDbContext），
/// 不在 SSO 这个 DbContext 的模型里——编译通过、运行时抛异常被 catch 吞掉，策略从未生效。
/// 这里的测试一旦再绑错类型，删除不会发生，断言立刻失败。
/// </summary>
public class CustomTokenRequestValidatorGrantCleanupTests : IDisposable
{
    const string RefreshTokenType = "refresh_token";

    readonly SqliteConnection _connection;
    readonly PersistedGrantDbContext _context;
    readonly DateTime _now = DateTime.UtcNow;

    public CustomTokenRequestValidatorGrantCleanupTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var dbOptions = new DbContextOptionsBuilder<PersistedGrantDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new PersistedGrantDbContext(dbOptions, new OperationalStoreOptions());
        _context.Database.EnsureCreated();
    }

    #region helpers

    GrantEntity Row(string key, string subjectId, string clientId, string? sessionId, bool consumed,
        string type = RefreshTokenType) => new()
    {
        Key = key,
        Type = type,
        SubjectId = subjectId,
        ClientId = clientId,
        SessionId = sessionId,
        CreationTime = _now.AddHours(-3),
        Expiration = _now.AddDays(30),
        ConsumedTime = consumed ? _now.AddHours(-1) : null,
        Data = "{}"
    };

    async Task SeedAsync(params GrantEntity[] rows)
    {
        _context.PersistedGrants.AddRange(rows);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    async Task<List<string>> RemainingKeysAsync()
        => (await _context.PersistedGrants.AsNoTracking().Select(g => g.Key).ToListAsync())
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

    static List<string> Keys(params string[] keys) => keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    static Client NewClient(string clientId, TokenUsage usage = TokenUsage.OneTimeOnly, bool offline = true) => new()
    {
        ClientId = clientId,
        RefreshTokenUsage = usage,
        AllowOfflineAccess = offline
    };

    /// <summary>refresh 请求：IS4 在调用自定义验证器前已赋值 RefreshToken / Subject（反编译 4.1.2 确认）。
    /// 链键取自 refresh token 的 AccessToken（sub / sid claim），与落库行的列同源；存量 App 链没有 sid claim</summary>
    static ValidatedTokenRequest RefreshRequest(string subjectId, string clientId, string? sessionId,
        TokenUsage usage = TokenUsage.OneTimeOnly, long? authTime = null)
    {
        var claims = new List<Claim> { new("sub", subjectId) };
        if (sessionId != null)
        {
            claims.Add(new Claim("sid", sessionId));
        }

        // 登录时刻（秒）：IS4 把它存在 refresh_token 的 AccessToken claims 里，续期不会改
        if (authTime != null)
        {
            claims.Add(new Claim("auth_time", authTime.Value.ToString()));
        }

        var refreshToken = new RefreshToken
        {
            CreationTime = DateTime.UtcNow.AddHours(-3),
            Lifetime = 2592000,
            AccessToken = new Token { ClientId = clientId, Claims = claims }
        };

        return new ValidatedTokenRequest
        {
            GrantType = "refresh_token",
            Client = NewClient(clientId, usage),
            RefreshToken = refreshToken,
            RefreshTokenHandle = "handle",
            Subject = refreshToken.Subject
        };
    }

    /// <summary>新登录请求：subject 已由 grant 验证器赋值；SessionId 仅 authorization_code / device_code 分支才有值，
    /// token-only 登录的 app: sid 由自定义验证器分配。</summary>
    /// <paramref name="requestedOffline"/> = 本次请求是否申请了 offline_access（scope 校验阶段写入
    /// <c>ValidatedResources.Resources.OfflineAccess</c>，null 表示该字段没被赋值）；
    /// 客户端本身默认 <c>AllowOfflineAccess=true</c>（与 AddClientDto 的默认一致）——"被允许"不等于"本次申请了"</summary>
    static ValidatedTokenRequest LoginRequest(string grantType, string subjectId, string clientId,
        string? sessionId = null, bool? requestedOffline = true, bool clientAllowsOffline = true, long? authTime = null) => new()
    {
        GrantType = grantType,
        Client = NewClient(clientId, offline: clientAllowsOffline),
        Subject = new ClaimsPrincipal(new ClaimsIdentity(authTime is null
            ? new[] { new Claim("sub", subjectId) }
            : new[] { new Claim("sub", subjectId), new Claim("auth_time", authTime.Value.ToString()) })),
        SessionId = sessionId,
        ValidatedResources = requestedOffline is null
            ? null!
            : new ResourceValidationResult(new Resources { OfflineAccess = requestedOffline.Value })
    };

    sealed class ActiveSessions : Masa.Auth.Web.Sso.Infrastructure.OnlineUser.IKickWatermarkReader
    {
        public string? RevokedSid { get; set; }

        /// <summary>sub 级水位线（踢全部，unix 毫秒），只对用户 "subject" 生效。</summary>
        public long? SubjectKickedAtMs { get; set; }

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => Task.FromResult((sub, sid, clientId) == ("subject", "revoked-sid", "web"));

        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        {
            long? latest = sid != null && sid == RevokedSid ? 100_999 : null;
            if (sub == "subject" && SubjectKickedAtMs is long subjectKick && (latest is null || subjectKick > latest))
            {
                latest = subjectKick;
            }

            return Task.FromResult(latest);
        }
    }

    async Task<Dictionary<string, object>> ValidateAsync(ValidatedTokenRequest request, PersistedGrantDbContext? context = null)
    {
        var validator = CreateValidator(
            context ?? _context, NullLogger<CustomTokenRequestValidator>.Instance, new ActiveSessions());
        var validationContext = new CustomTokenRequestValidationContext
        {
            Result = new TokenRequestValidationResult(request)
        };

        await validator.ValidateAsync(validationContext);

        Assert.False(validationContext.Result.IsError);
        return validationContext.Result.CustomResponse;
    }

    sealed class ThrowingReader : Masa.Auth.Web.Sso.Infrastructure.OnlineUser.IKickWatermarkReader
    {
        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub) => throw new InvalidOperationException("redis down");

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => throw new InvalidOperationException("redis down");
    }

    [Fact]
    public async Task Refresh_WatermarkStoreFailure_IsFailOpenAndDoesNotErrorTheGrant()
    {
        // 水位线读失败（Redis 宕机 / 超时）不能让全体续期变成 500 / invalid_grant：按未被踢处理，
        // 已被删掉的 refresh 行仍会由 IS4 自身判 invalid_grant 兜底
        var validator = CreateValidator(
            _context, NullLogger<CustomTokenRequestValidator>.Instance, new ThrowingReader());
        var validationContext = new CustomTokenRequestValidationContext
        {
            Result = new TokenRequestValidationResult(RefreshRequest("subject", "mobile", "sid-1", authTime: 100))
        };

        await validator.ValidateAsync(validationContext);

        Assert.False(validationContext.Result.IsError);
    }

    [Fact]
    public async Task RotationAlreadyValidatedBeforeKick_LateReplacementCannotRefresh_AndFreshLoginCan()
    {
        var state = new ActiveSessions();
        var validator = CreateValidator(_context, NullLogger<CustomTokenRequestValidator>.Instance, state);
        async Task<bool> Allowed(ValidatedTokenRequest request)
        {
            var ctx = new CustomTokenRequestValidationContext { Result = new TokenRequestValidationResult(request) };
            await validator.ValidateAsync(ctx);
            return !ctx.Result.IsError;
        }
        // 续期请求：auth_time 是登录时刻（秒），续期不会刷新它
        ValidatedTokenRequest Rotation(string sid, long authTime) => RefreshRequest("subject", "mobile", sid, authTime: authTime);

        var first = LoginRequest("password", "subject", "mobile");
        Assert.True(await Allowed(first));
        Assert.True(await Allowed(Rotation(first.SessionId, 100))); // validation before deletion
        state.RevokedSid = first.SessionId;
        Assert.False(await Allowed(Rotation(first.SessionId, 100))); // replacement issued after deletion
        Assert.True(await Allowed(Rotation("app:second-phone", 100)));
        state.SubjectKickedAtMs = 200_000; // global kick while the second phone is rotating
        Assert.False(await Allowed(Rotation("app:second-phone", 100)));
        Assert.False(await Allowed(Rotation("app:legacy", 100)));
        // 全局踢之后重新登录：新登录的 refresh_token 带晚于水位线的 auth_time，无需任何"绑定"即可续期
        var fresh = LoginRequest("password", "subject", "mobile");
        Assert.True(await Allowed(fresh));
        Assert.True(await Allowed(Rotation(fresh.SessionId, 201)));
    }

    [Theory]
    [InlineData("refresh_token", 199, true)]        // 登录早于 sub 级水位线（踢全部）：令牌端点拒绝
    [InlineData("refresh_token", 200, false)]       // 与踢人同一秒：按未被踢，不误伤刚重登的用户
    [InlineData("refresh_token", 201, false)]
    [InlineData("authorization_code", 199, true)]   // 踢全部之前发出的授权码同样拒绝
    [InlineData("authorization_code", 201, false)]
    public async Task SubjectWatermark_RejectsOnlyLoginsThatPredateIt(string grantType, long authTime, bool rejected)
    {
        var state = new ActiveSessions { SubjectKickedAtMs = 200_999 };
        var validator = CreateValidator(_context, NullLogger<CustomTokenRequestValidator>.Instance, state);
        var request = grantType == "refresh_token"
            ? RefreshRequest("subject", "web", "browser-sid", authTime: authTime)
            : LoginRequest("authorization_code", "subject", "web", "browser-sid", authTime: authTime);
        var context = new CustomTokenRequestValidationContext { Result = new TokenRequestValidationResult(request) };

        await validator.ValidateAsync(context);

        Assert.Equal(rejected, context.Result.IsError);
        if (rejected) Assert.Equal("invalid_grant", context.Result.Error);
    }

    [Fact]
    public async Task SubjectWatermark_DoesNotRejectAnotherUser_AndNeedsNoSid()
    {
        var state = new ActiveSessions { SubjectKickedAtMs = 200_000 };
        var validator = CreateValidator(_context, NullLogger<CustomTokenRequestValidator>.Instance, state);
        async Task<bool> Rejected(ValidatedTokenRequest request)
        {
            var context = new CustomTokenRequestValidationContext { Result = new TokenRequestValidationResult(request) };
            await validator.ValidateAsync(context);
            return context.Result.IsError;
        }

        Assert.False(await Rejected(RefreshRequest("someone-else", "web", "browser-sid", authTime: 100)));
        // 回填 sid 之前签发的 refresh_token 没有 sid：sub 级水位线照样命中
        Assert.True(await Rejected(RefreshRequest("subject", "web", sessionId: null, authTime: 100)));
    }

    [Fact]
    public async Task RefreshValidatedBeforeKick_RejectsBeforeIssuance()
    {
        var request = RefreshRequest("subject", "web", "revoked-sid");
        var context = new CustomTokenRequestValidationContext { Result = new TokenRequestValidationResult(request) };
        await CreateValidator(_context, NullLogger<CustomTokenRequestValidator>.Instance, new ActiveSessions()).ValidateAsync(context);
        Assert.True(context.Result.IsError);
        Assert.Equal("invalid_grant", context.Result.Error);
    }

    /// <summary>一组固定的"不该被动"的邻居行 + 目标链上的几种行，覆盖 Type / 用户 / 客户端 / 会话各维度</summary>
    GrantEntity[] SeedRowsAroundAppChain() => new[]
    {
        // 目标 App 链 (sub-1, app, sid=null)
        Row("app-consumed-1", "sub-1", "app", null, consumed: true),
        Row("app-consumed-2", "sub-1", "app", null, consumed: true),
        Row("app-alive", "sub-1", "app", null, consumed: false),
        // 邻居：同用户同客户端的 Web 链 / 其他客户端 / 其他用户
        Row("web-consumed", "sub-1", "app", "sid-1", consumed: true),
        Row("web-alive", "sub-1", "app", "sid-1", consumed: false),
        Row("other-client-consumed", "sub-1", "other-app", null, consumed: true),
        Row("other-sub-consumed", "sub-2", "app", null, consumed: true),
        // 邻居：其他 Type（即便 ConsumedTime 有值也不动）
        Row("consent", "sub-1", "app", null, consumed: true, type: "user_consent"),
        Row("auth-code", "sub-1", "app", null, consumed: true, type: "authorization_code"),
        Row("portal", "sub-1", "sso_session", null, consumed: false, type: "sso_session"),
    };

    #endregion

    #region refresh：修剪已消费行

    [Fact]
    public async Task Refresh_AppChain_PrunesOnlyConsumedRowsOfThatChain()
    {
        await SeedAsync(SeedRowsAroundAppChain());

        var response = await ValidateAsync(RefreshRequest("sub-1", "app", sessionId: null));

        // 只删目标链上的已消费行；存活行必须还在（refresh 不能触发"顶号"清理，否则正在续期的会话自杀）
        Assert.Equal(
            Keys("app-alive", "web-consumed", "web-alive", "other-client-consumed", "other-sub-consumed",
                "consent", "auth-code", "portal"),
            await RemainingKeysAsync());
        // 原有行为不变
        Assert.Equal("v1.0", response["api_version"]);
    }

    [Fact]
    public async Task Refresh_WebChain_PrunesBySessionId_AppChainUntouched()
    {
        await SeedAsync(
            Row("sid1-consumed", "sub-1", "web", "sid-1", consumed: true),
            Row("sid1-alive", "sub-1", "web", "sid-1", consumed: false),
            Row("sid2-consumed", "sub-1", "web", "sid-2", consumed: true),
            // App 链（SessionId 为 null）不能被 Web 链的修剪波及：null 不是"不过滤"
            Row("app-consumed", "sub-1", "web", null, consumed: true));

        await ValidateAsync(RefreshRequest("sub-1", "web", sessionId: "sid-1"));

        Assert.Equal(
            Keys("sid1-alive", "sid2-consumed", "app-consumed"),
            await RemainingKeysAsync());
    }

    [Fact]
    public async Task Refresh_ReUseClient_DoesNotPrune()
    {
        // ReUse 不轮换，正常情况下没有已消费行；即便有，也不是本策略的处理对象
        await SeedAsync(
            Row("app-consumed", "sub-1", "app", null, consumed: true),
            Row("app-alive", "sub-1", "app", null, consumed: false));

        await ValidateAsync(RefreshRequest("sub-1", "app", sessionId: null, usage: TokenUsage.ReUse));

        Assert.Equal(Keys("app-consumed", "app-alive"), await RemainingKeysAsync());
    }

    [Fact]
    public async Task Refresh_KeepsNewestSignalAfterRotation()
    {
        // 模拟一次完整轮换：修剪发生在签发之前；之后 IS4 把当前行标记已消费并插入新行。
        // 链上最终只剩 2 行，且已消费行带着"最近续期时刻"
        await SeedAsync(
            Row("old-consumed-1", "sub-1", "app", null, consumed: true),
            Row("old-consumed-2", "sub-1", "app", null, consumed: true),
            Row("current", "sub-1", "app", null, consumed: false));

        await ValidateAsync(RefreshRequest("sub-1", "app", sessionId: null));

        // 签发阶段（IS4 DefaultRefreshTokenService.UpdateRefreshTokenAsync）：当前行标记已消费 + 新行
        var current = await _context.PersistedGrants.SingleAsync(g => g.Key == "current");
        var rotatedAt = DateTime.UtcNow;
        current.ConsumedTime = rotatedAt;
        _context.PersistedGrants.Add(Row("next", "sub-1", "app", null, consumed: false));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var rows = await _context.PersistedGrants.AsNoTracking().ToListAsync();
        Assert.Equal(Keys("current", "next"), rows.Select(r => r.Key).OrderBy(k => k, StringComparer.Ordinal).ToList());
        Assert.Equal(rotatedAt, rows.Single(r => r.Key == "current").ConsumedTime);
        Assert.Null(rows.Single(r => r.Key == "next").ConsumedTime);
    }

    #endregion

    #region refresh：回填 sid（IS4 的 refresh 分支不给 ValidatedRequest.SessionId 赋值，续期签出的令牌会丢 sid）

    [Fact]
    public async Task Refresh_WebChain_BackfillsSessionIdFromTheRefreshToken()
    {
        var request = RefreshRequest("sub-1", "web", sessionId: "sid-1");
        Assert.Null(request.SessionId); // IS4 refresh 分支的原始状态：不赋值

        await ValidateAsync(request);

        Assert.Equal("sid-1", request.SessionId);
    }

    [Fact]
    public async Task Refresh_AppChain_DoesNotBackfillSessionId()
    {
        // App 渠道（纯 token 登录）的 refresh token 没有 sid：保持"无 sid"，不能被回填成空串或别的值
        var request = RefreshRequest("sub-1", "app", sessionId: null);

        await ValidateAsync(request);

        Assert.Null(request.SessionId);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("urn:ietf:params:oauth:grant-type:token-exchange")]
    public async Task NonRefreshGrant_DoesNotBackfillSessionId(string grantType)
    {
        // 回填只认 refresh_token 授权类型。真实管线里非 refresh 请求不会带 RefreshToken，这里特意挂一个带 sid 的，
        // 让"授权类型守卫"成为唯一能挡住回填的条件
        var request = RefreshRequest("sub-1", "web", sessionId: "sid-1");
        request.GrantType = grantType;

        await ValidateAsync(request);

        Assert.Null(request.SessionId);
    }

    [Fact]
    public async Task Refresh_WithSessionIdAlreadySet_DoesNotOverwriteIt()
    {
        // 将来 IS4 若自己给 refresh 请求赋了 SessionId，回填不能覆盖它
        var request = RefreshRequest("sub-1", "web", sessionId: "sid-from-refresh-token");
        request.SessionId = "sid-already-on-request";

        await ValidateAsync(request);

        Assert.Equal("sid-already-on-request", request.SessionId);
    }

    #endregion

    #region 新登录：单活 App 会话（后登录顶掉先登录）

    static string AppSid() => OnlineUserConsts.AppSessionPrefix + Guid.NewGuid().ToString("N");

    /// <summary>目标链 (sub-1, app) 上"带 app: sid 的上一次登录"（1 存活 + 1 已消费）。
    /// 与 <see cref="SeedRowsAroundAppChain"/> 里 sid 为空的存量行一起构成要被新登录清掉的整条链。</summary>
    GrantEntity[] PreviousAppLoginRows() => new[]
    {
        Row("app-previous-consumed", "sub-1", "app", AppSid(), consumed: true),
        Row("app-previous-alive", "sub-1", "app", AppSid(), consumed: false),
    };

    /// <summary>带 app: sid、但**不属于**目标 (sub-1, app) 的邻居：其他客户端 / 其他用户 / 非 refresh_token 类型</summary>
    GrantEntity[] AppSidNeighbourRows() => new[]
    {
        Row("other-client-app-alive", "sub-1", "other-app", AppSid(), consumed: false),
        Row("other-sub-app-alive", "sub-2", "app", AppSid(), consumed: false),
        Row("reference-app", "sub-1", "app", AppSid(), consumed: false, type: "reference_token"),
    };

    /// <summary>新登录后必须原样保留的全部行：目标链之外的每一个维度都各有一行守着</summary>
    static List<string> SurvivorsOfNewLogin() => Keys(
        "web-consumed", "web-alive", "other-client-consumed", "other-sub-consumed", "consent", "auth-code", "portal",
        "other-client-app-alive", "other-sub-app-alive", "reference-app");

    [Fact]
    public async Task PasswordLogin_RemovesEveryPreviousAppLoginOfTheSameUserAndClient()
    {
        await SeedAsync(SeedRowsAroundAppChain().Concat(PreviousAppLoginRows()).Concat(AppSidNeighbourRows()).ToArray());

        var login = LoginRequest("password", "sub-1", "app");
        await ValidateAsync(login);

        Assert.StartsWith(OnlineUserConsts.AppSessionPrefix, login.SessionId);
        // 存量（sid 为空）与带 app: sid 的上一次登录都清掉；本次登录的行此刻还没写入，不会误删
        Assert.Equal(SurvivorsOfNewLogin(), await RemainingKeysAsync());
    }

    [Theory]
    [InlineData("urn:ietf:params:oauth:grant-type:token-exchange", null, true, true)] // 管理员模拟（RFC 8693 token-exchange）：不能杀被模拟者的真实会话
    [InlineData("impersonation", null, true, true)]         // 旧版管理员模拟（已过时但仍在服务）：同样不能杀被模拟者的真实会话
    [InlineData("password", null, false, true)]             // 客户端允许 offline_access，但本次没申请：不会签发新 refresh_token，不能清旧会话
    [InlineData("password", null, null, true)]              // scope 校验结果缺失：按"未申请"处理
    [InlineData("password", null, false, false)]            // 客户端不允许 offline_access：同样不会产生会话行
    [InlineData("authorization_code", "sid-1", true, true)] // 浏览器 code 流（有 sid）：Web 渠道，不在单活范围
    public async Task Login_ExcludedCases_DoNotRevokeAnything(
        string grantType, string? sessionId, bool? requestedOffline, bool clientAllowsOffline)
    {
        await SeedAsync(SeedRowsAroundAppChain().Concat(PreviousAppLoginRows()).Concat(AppSidNeighbourRows()).ToArray());

        var before = await RemainingKeysAsync();
        Assert.Contains(before, key => key.StartsWith("app-previous")); // 被删对象确实在库里，断言不是假通过
        await ValidateAsync(LoginRequest(grantType, "sub-1", "app", sessionId, requestedOffline, clientAllowsOffline));

        Assert.Equal(before, await RemainingKeysAsync());
    }

    [Fact]
    public async Task Refresh_DoesNotTriggerSingleActiveCleanup()
    {
        // 续期只修剪自己链上的已消费行（ConsumedInChain），不能顶掉同一用户同一客户端的其他 App 登录
        await SeedAsync(PreviousAppLoginRows());

        var request = RefreshRequest("sub-1", "app", AppSid());
        await ValidateAsync(request);

        Assert.Equal(Keys("app-previous-alive", "app-previous-consumed"), await RemainingKeysAsync());
    }

    #endregion

    [Fact]
    public async Task DeleteFailure_IsSwallowed_AndDoesNotBlockTokenRequest()
    {
        // 清理是尽力而为：数据库不可用时只记 Warning，不能让登录 / 刷新失败
        await SeedAsync(Row("app-consumed", "sub-1", "app", null, consumed: true));
        var brokenOptions = new DbContextOptionsBuilder<PersistedGrantDbContext>()
            .UseSqlite(new SqliteConnection("DataSource=:memory:"))
            .Options;
        var broken = new PersistedGrantDbContext(brokenOptions, new OperationalStoreOptions());
        await broken.DisposeAsync();

        var refreshResponse = await ValidateAsync(RefreshRequest("sub-1", "app", sessionId: null), broken);
        var loginResponse = await ValidateAsync(LoginRequest("password", "sub-1", "app"), broken);

        Assert.Equal("v1.0", refreshResponse["api_version"]);
        Assert.Equal("v1.0", loginResponse["api_version"]);
        Assert.Equal(Keys("app-consumed"), await RemainingKeysAsync());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    static CustomTokenRequestValidator CreateValidator(
        PersistedGrantDbContext ctx,
        Microsoft.Extensions.Logging.ILogger<CustomTokenRequestValidator> logger,
        Masa.Auth.Web.Sso.Infrastructure.OnlineUser.IKickWatermarkReader kickReader)
    {
        var httpAccessor = new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        return new CustomTokenRequestValidator(ctx, logger, kickReader,
            new NullAgentCatalog(), new EmptyResourceStore(), httpAccessor, new EmptyMcpCatalog());
    }

    sealed class EmptyMcpCatalog : Masa.Auth.Web.Sso.Infrastructure.Mcp.IMcpResourceCatalog
    {
        public Task<IReadOnlySet<string>> GetScopeNamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    sealed class NullAgentCatalog : Masa.Auth.Web.Sso.Infrastructure.Agents.IAgentCatalogClient
    {
        public Task<Masa.Auth.Contracts.Admin.Agents.AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Masa.Auth.Contracts.Admin.Agents.AgentCatalogEntry?>(null);
    }

    sealed class EmptyResourceStore : IdentityServer4.Stores.IResourceStore
    {
        public Task<IEnumerable<IdentityServer4.Models.IdentityResource>> FindIdentityResourcesByScopeNameAsync(IEnumerable<string> scopeNames) =>
            Task.FromResult<IEnumerable<IdentityServer4.Models.IdentityResource>>(Array.Empty<IdentityServer4.Models.IdentityResource>());
        public Task<IEnumerable<IdentityServer4.Models.ApiScope>> FindApiScopesByNameAsync(IEnumerable<string> scopeNames) =>
            Task.FromResult<IEnumerable<IdentityServer4.Models.ApiScope>>(Array.Empty<IdentityServer4.Models.ApiScope>());
        public Task<IEnumerable<IdentityServer4.Models.ApiResource>> FindApiResourcesByScopeNameAsync(IEnumerable<string> scopeNames) =>
            Task.FromResult<IEnumerable<IdentityServer4.Models.ApiResource>>(Array.Empty<IdentityServer4.Models.ApiResource>());
        public Task<IEnumerable<IdentityServer4.Models.ApiResource>> FindApiResourcesByNameAsync(IEnumerable<string> apiResourceNames) =>
            Task.FromResult<IEnumerable<IdentityServer4.Models.ApiResource>>(Array.Empty<IdentityServer4.Models.ApiResource>());
        public Task<IdentityServer4.Models.Resources> GetAllResourcesAsync() => Task.FromResult(new IdentityServer4.Models.Resources());
    }
}
