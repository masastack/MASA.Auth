// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Service.Admin.Application.Logs.Commands;
using Masa.Auth.Service.Admin.Domain.Subjects.Services;
using Masa.Auth.Service.Admin.Infrastructure;
using Masa.Auth.Service.Admin.Services;
using Masa.BuildingBlocks.Authentication.Identity;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Enums;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Enums;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// KickUserAsync 的步骤顺序：快照 → Redis（水位线、Stream）→ 最后删行。
/// DB 与 Redis 不在同一事务里，靠"删行放最后"换取可重试性：Redis 失败时 DB 毫无变化，
/// 重试能用完整的快照重建 sid 水位线与 backchannel 目标；若先删行，重试时快照为空，这些信息就永久丢了。
/// </summary>
public class OnlineUserKickFlowTests : IDisposable
{
    const string Sub = "11111111-1111-1111-1111-111111111111";
    static readonly Guid OperatorId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    const string OperatorName = "管理员";

    const int SeededRowCount = 5;

    readonly SqliteAuthDb _db = new();

    public OnlineUserKickFlowTests()
    {
        _db.Context.Set<PersistedGrant>().AddRange(
            // 浏览器 sid-1：两个客户端 + 门户行
            Grant("rt-a1", "refresh_token", "webapp", "sid-1"),
            Grant("rt-a3", "refresh_token", "webapp2", "sid-1"),
            Grant("sso-session:a:sid-1", OnlineUserConsts.PortalSessionType, OnlineUserConsts.PortalSessionType, "sid-1"),
            // App（无 sid）
            Grant("rt-a4", "refresh_token", "app1", null),
            // 授权同意：踢人不删
            Grant("consent-a1", OnlineUserConsts.UserConsentType, "webapp", null));
        _db.Context.SaveChanges();
    }

    [Fact]
    public async Task Kick_WritesRedisFirst_AndDeletesRowsLast()
    {
        var redis = new RedisRecorder(_db, Sub);
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var result = await KickAsync(new KickOnlineUserModel(Sub, AllSessions: true), redis);

        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 踢全部：sub 水位线 + Stream 通知
        Assert.Equal(new[] { "StringSetAsync", "StreamAddAsync" }, redis.Calls);
        Assert.Equal(new[] { OnlineUserConsts.KickedAtSubjectKey(Sub) }, redis.StringSetKeys);
        // 水位线的值是踢人时刻（unix 毫秒，各检查点拿它与登录时刻比较）；库里没有客户端时 TTL 就是 Cookie 最长寿命（默认配置）
        var watermark = Assert.Single(redis.StringSetWrites);
        Assert.InRange(long.Parse(watermark.Value), before, after);
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, watermark.Expiry);
        // 两次 Redis 写入发生时，行都还在
        Assert.All(redis.RowsAtCall, n => Assert.Equal(SeededRowCount, n));
        // 最终只剩 user_consent
        Assert.Equal(1, CountRows());
        var ok = Assert.IsType<Ok<KickOnlineUserResultDto>>(result);
        Assert.Equal(4, ok.Value!.RemovedGrants);
    }

    // ---------------------------------------------------------------- 水位线 TTL：Cookie 寿命与库里客户端的刷新令牌寿命，每次踢人现读

    [Fact]
    public async Task Kick_WatermarkTtl_FollowsTheLongestRefreshTokenLifetimeInTheDatabase()
    {
        // 水位线 TTL 不是常量：取 Cookie 最长寿命与库里客户端刷新令牌绝对寿命中较大的一个。
        // 这里 Cookie 30 天、客户端最长 45 天，三类键（踢单个客户端 / 踢浏览器会话 / 踢全部）都要活满 45 天
        AddClient("long-lived", Days(45));
        AddClient("short-lived", Days(3));

        var ttls = await WatermarkTtlOfEachKickAsync();

        Assert.All(ttls, ttl => Assert.Equal(TimeSpan.FromDays(45), ttl));
    }

    [Fact]
    public async Task Kick_WatermarkTtl_FallsBackToTheCookieLifetime_WhenEveryClientIsShorter()
    {
        AddClient("short-lived", Days(3));

        var ttls = await WatermarkTtlOfEachKickAsync();

        Assert.All(ttls, ttl => Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, ttl));
    }

    [Theory]
    [InlineData(TokenExpiration.Sliding, 0, null)]               // 滑动 + 绝对寿命 0：只要持续使用就永不过期，水位线不能设 TTL
    [InlineData(TokenExpiration.Absolute, 0, 30)]                // Absolute 模式下 0 不是"永不过期"，不参与，取 Cookie 寿命
    [InlineData(TokenExpiration.Sliding, 3 * 24 * 60 * 60, 30)]  // 滑动但有绝对寿命：按它算，这里比 Cookie 短
    [InlineData(TokenExpiration.Sliding, 45 * 24 * 60 * 60, 45)]
    public async Task Kick_WatermarkTtl_HasNoExpiry_OnlyWhenARefreshTokenNeverExpires(
        TokenExpiration expiration, int absoluteSeconds, int? expectedDays)
    {
        AddClient("client", absoluteSeconds, expiration);

        var ttls = await WatermarkTtlOfEachKickAsync();

        var expected = expectedDays is int days ? TimeSpan.FromDays(days) : (TimeSpan?)null;
        Assert.All(ttls, ttl => Assert.Equal(expected, ttl));
    }

    [Fact]
    public async Task Kick_WatermarkTtl_IgnoresClientsThatCannotHoldARefreshToken()
    {
        // 已禁用的、不允许 offline_access 的客户端拿不到刷新令牌：寿命配得再长，甚至"永不过期"，都不参与
        AddClient("disabled", Days(90), enabled: false);
        AddClient("no-offline", Days(90), allowOfflineAccess: false);
        AddClient("disabled-endless", 0, TokenExpiration.Sliding, enabled: false);
        AddClient("no-offline-endless", 0, TokenExpiration.Sliding, allowOfflineAccess: false);

        var ttls = await WatermarkTtlOfEachKickAsync();

        Assert.All(ttls, ttl => Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, ttl));
    }

    [Fact]
    public async Task Kick_FailsBeforeAnyRedisWriteOrDelete_WhenTheClientLifetimesCannotBeRead()
    {
        // 读客户端寿命和快照一样是读库，排在任何 Redis 写之前：读不到时 Redis 与 DB 都没有变化，管理员重试即可完整重做
        var clientQuery = new ClientQueryGate();
        using var db = new SqliteAuthDb(clientQuery);
        db.Context.Set<PersistedGrant>().Add(Grant("rt-a1", "refresh_token", "webapp", "sid-1"));
        db.Context.SaveChanges();
        var redis = new RedisRecorder(db, Sub);

        clientQuery.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            redis.NewKickService().KickAsync(new KickOnlineUserModel(Sub, AllSessions: true)));

        Assert.Empty(redis.Calls);
        clientQuery.Fail = false;
        Assert.Equal(1, db.Context.Set<PersistedGrant>().AsNoTracking().Count(g => g.SubjectId == Sub));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KickClient_PreservesPortalAndSiblingAndMarksEvenOnRetry(bool retry)
    {
        var model = new KickOnlineUserModel(Sub, "sid-1", "webapp");
        if (retry) await KickAsync(model, new RedisRecorder(_db, Sub));
        var recorder = new RedisRecorder(_db, Sub);
        await KickAsync(model, recorder);
        Assert.Equal(OnlineUserConsts.RevokedClientSessionKey(Sub, "sid-1", "webapp"), Assert.Single(recorder.StringSetKeys));
        Assert.Equal(4, CountRows());
        Assert.False(await _db.Context.Set<PersistedGrant>().AnyAsync(g => g.Key == "rt-a1"));
    }

    [Fact]
    public async Task KickBrowserSession_WithAnEmptySnapshot_StillWritesTheSessionWatermark()
    {
        // 目标 sid 的行已不在库里（列表查询与踢人之间过期 / 被清理 / 被并发删掉）：快照为空，
        // 但浏览器 Cookie 可能还活着——sid 水位线必须照样写，否则踢人返回成功却不生效。
        // 删除 0 行不算失败：水位线已生效，RemovedGrants 如实报 0。
        var redis = new RedisRecorder(_db, Sub);

        var result = await redis.NewKickService().KickAsync(new KickOnlineUserModel(Sub, SessionId: "sid-gone"));

        Assert.Equal(new[] { "StringSetAsync" }, redis.Calls);
        Assert.Equal(new[] { OnlineUserConsts.KickedAtSessionKey("sid-gone") }, redis.StringSetKeys);
        Assert.Equal(0, result.RemovedGrants);
        Assert.Equal(SeededRowCount, CountRows());
    }

    [Theory]
    [InlineData("StringSetAsync")]
    [InlineData("StreamAddAsync")]
    public async Task Kick_RedisFails_LeavesRowsUntouched_AndRetryRebuildsWatermarkAndTargets(string failingCall)
    {
        var model = new KickOnlineUserModel(Sub, SessionId: "sid-1");

        var audits = new List<AddOperationLogCommand>();

        // 第一次：Redis 在水位线或 Stream 步骤失败 → 异常抛出，DB 毫无变化，也没有审计（审计在踢人生效之后才写）
        var broken = new RedisRecorder(_db, Sub) { FailOn = failingCall };
        await Assert.ThrowsAsync<InvalidOperationException>(() => KickAsync(model, broken, CaptureAudits(audits)));
        Assert.Equal(SeededRowCount, CountRows());
        Assert.Empty(audits);

        // 重试：快照仍完整，sid 水位线与通知目标都能重建，且这次删行完成、审计写一条
        var healthy = new RedisRecorder(_db, Sub);
        var result = await KickAsync(model, healthy, CaptureAudits(audits));
        Assert.Single(audits);

        Assert.Equal(new[] { "StringSetAsync", "StreamAddAsync" }, healthy.Calls);
        Assert.Equal(new[] { OnlineUserConsts.KickedAtSessionKey("sid-1") }, healthy.StringSetKeys);

        var message = JsonSerializer.Deserialize<KickRequestMessage>(Assert.Single(healthy.StreamPayloads))!;
        var target = Assert.Single(message.Targets);
        Assert.Equal("sid-1", target.SessionId);
        Assert.Equal(new[] { "webapp", "webapp2" }, target.ClientIds.OrderBy(c => c, StringComparer.Ordinal).ToArray());

        var ok = Assert.IsType<Ok<KickOnlineUserResultDto>>(result);
        Assert.Equal(3, ok.Value!.RemovedGrants); // rt-a1 + rt-a3 + 门户行
        Assert.Equal(2, CountRows()); // rt-a4（App，不属于该浏览器）+ consent
    }

    // ---------------------------------------------------------------- 共享服务（端点与账号生命周期触发点共用）

    [Fact]
    public async Task Kick_RejectsAnIllegalModel_BeforeAnyRedisWriteOrDelete()
    {
        var redis = new RedisRecorder(_db, Sub);

        // 没有目标：既不是 AllSessions，也没给 SessionId
        await Assert.ThrowsAsync<ArgumentException>(() =>
            NewKickService(redis).KickAsync(new KickOnlineUserModel(Sub)));

        Assert.Empty(redis.Calls);
        Assert.Equal(SeededRowCount, CountRows());
    }

    [Fact]
    public async Task Endpoint_AnswersBadRequestForAnIllegalModel_WithoutTouchingRedisRowsOrAudit()
    {
        var redis = new RedisRecorder(_db, Sub);
        var audits = new List<AddOperationLogCommand>();

        var result = await KickAsync(new KickOnlineUserModel(Sub), redis, CaptureAudits(audits));

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(redis.Calls);
        Assert.Equal(SeededRowCount, CountRows());
        Assert.Empty(audits);
    }

    // ---------------------------------------------------------------- 审计：只记管理员手动强制下线，由端点负责
    // 账号停用等触发点不写踢人审计（见 AccountLifecycleKickTests），踢人服务本身没有审计依赖

    [Fact]
    public async Task Endpoint_AuditsTheKick_WithTheOperatorAndTheirName()
    {
        var audits = new List<AddOperationLogCommand>();

        var result = await KickAsync(new KickOnlineUserModel(Sub, AllSessions: true), new RedisRecorder(_db, Sub), CaptureAudits(audits));

        Assert.IsType<Ok<KickOnlineUserResultDto>>(result);
        var audit = Assert.Single(audits);
        Assert.Equal(OperatorId, audit.Operator);
        Assert.Equal(OperatorName, audit.OperatorName);
        Assert.Equal(OperationTypes.SignOut, audit.OperationType);
        Assert.StartsWith("管理员强制下线：", audit.OperationDescription);
        Assert.Contains(Sub, audit.OperationDescription);
        Assert.Contains("4 条授权记录", audit.OperationDescription);
    }

    [Fact]
    public async Task Endpoint_AuditsTheKick_WithTheUserIdWhenTheOperatorIsNotInTheCache()
    {
        // 审计行要求姓名非空：缓存里取不到操作人时落用户 Id，而不是整条审计丢掉
        var audits = new List<AddOperationLogCommand>();
        var someoneElse = KickTestKit.OperaterProviderOf(Guid.NewGuid(), "别人");

        await KickAsync(new KickOnlineUserModel(Sub, AllSessions: true), new RedisRecorder(_db, Sub), CaptureAudits(audits), someoneElse);

        var audit = Assert.Single(audits);
        Assert.Equal(OperatorId, audit.Operator);
        Assert.Equal(OperatorId.ToString(), audit.OperatorName);
    }

    [Fact]
    public async Task Endpoint_AuditFailure_DoesNotFailAKickThatAlreadyTookEffect()
    {
        var failingBus = StubProxy.Create<IEventBus>((method, _) =>
            method.Name == "PublishAsync"
                ? (true, Task.FromException(new InvalidOperationException("audit store is down")))
                : (false, null));
        var redis = new RedisRecorder(_db, Sub);

        var result = await KickAsync(new KickOnlineUserModel(Sub, AllSessions: true), redis, failingBus);

        var ok = Assert.IsType<Ok<KickOnlineUserResultDto>>(result);
        Assert.Equal(4, ok.Value!.RemovedGrants);
        Assert.Equal(1, CountRows());
        Assert.Equal(new[] { "StringSetAsync", "StreamAddAsync" }, redis.Calls);
    }

    [Theory]
    [InlineData(null, null, true, "全部会话")]
    [InlineData("sid-1", null, false, "浏览器会话")]
    [InlineData("sid-1", "webapp", false, "浏览器会话中的单个客户端")]
    [InlineData("app:sid", null, false, "单个 App 登录会话")]
    public void KickDescription_NamesTheReasonAndTheScope(string? sessionId, string? clientId, bool all, string scope)
    {
        var text = OnlineUserService.BuildKickDescription(
            new KickOnlineUserModel(Sub, sessionId, clientId, all), 3, new List<string> { "webapp" });

        Assert.StartsWith("管理员强制下线：", text);
        Assert.Contains(Sub, text);
        Assert.Contains(scope, text);
        Assert.Contains("3 条授权记录", text);
        Assert.Contains("（webapp）", text);
    }

    // ----------------------------------------------------------------

    /// <summary>
    /// 经端点方法踢人（端点 → <see cref="UserKickDomainService"/>）。<paramref name="eventBus"/> 默认桩什么都不收集，
    /// 需要断言审计时传 <see cref="CaptureAudits"/>；<paramref name="operater"/> 默认能解析出当前操作人（<see cref="OperatorId"/>）。
    /// </summary>
    async Task<IResult> KickAsync(
        KickOnlineUserModel model, RedisRecorder redis, IEventBus? eventBus = null, OperaterProvider? operater = null)
    {
        var userContext = StubProxy.Create<IUserContext>((method, _) =>
            method.Name == "GetUserId" ? (true, OperatorId) : (false, null));

        // ServiceBase 的构造函数要求宿主里有 WebApplication（注册路由用），而 KickUserAsync 不使用任何实例状态，
        // 所以跳过构造函数创建实例
        var service = (OnlineUserService)RuntimeHelpers.GetUninitializedObject(typeof(OnlineUserService));
        return await service.KickUserAsync(
            model,
            NewKickService(redis),
            eventBus ?? StubProxy.Create<IEventBus>(),
            operater ?? KickTestKit.OperaterProviderOf(OperatorId, OperatorName),
            userContext,
            NullLogger<OnlineUserService>.Instance);
    }

    static UserKickDomainService NewKickService(RedisRecorder redis) => redis.NewKickService();

    static IEventBus CaptureAudits(List<AddOperationLogCommand> audits) => KickTestKit.CaptureAudits(audits);

    int CountRows() => _db.Context.Set<PersistedGrant>().AsNoTracking().Count(g => g.SubjectId == Sub);

    static PersistedGrant Grant(string key, string type, string client, string? sid)
        => KickTestKit.Grant(Sub, key, type, client, sid);

    static int Days(int days) => days * 24 * 60 * 60;

    /// <summary>
    /// 三种踢法各写一个水位线键：踢浏览器会话里的单个客户端（撤销标记）、踢整个浏览器会话（sid 级）、踢全部（sub 级），返回各键的 TTL。
    /// 从范围小的踢起：sid 级键按被删行的 sid 写，sid-1 的行得还在。
    /// </summary>
    async Task<TimeSpan?[]> WatermarkTtlOfEachKickAsync()
    {
        var kicks = new (KickOnlineUserModel Model, string ExpectedKey)[]
        {
            (new KickOnlineUserModel(Sub, "sid-1", "webapp"), OnlineUserConsts.RevokedClientSessionKey(Sub, "sid-1", "webapp")),
            (new KickOnlineUserModel(Sub, SessionId: "sid-1"), OnlineUserConsts.KickedAtSessionKey("sid-1")),
            (new KickOnlineUserModel(Sub, AllSessions: true), OnlineUserConsts.KickedAtSubjectKey(Sub))
        };

        var ttls = new List<TimeSpan?>();
        foreach (var (model, expectedKey) in kicks)
        {
            var redis = new RedisRecorder(_db, Sub);
            await redis.NewKickService().KickAsync(model);

            var write = Assert.Single(redis.StringSetWrites);
            Assert.Equal(expectedKey, write.Key);
            ttls.Add(write.Expiry);
        }

        return ttls.ToArray();
    }

    /// <summary>Client 的属性是 private set（实体按 DDD 风格封装），测试里经反射造出库里各种取值的客户端</summary>
    void AddClient(string clientId, int absoluteRefreshTokenSeconds, TokenExpiration refreshTokenExpiration = TokenExpiration.Absolute,
        bool enabled = true, bool allowOfflineAccess = true)
    {
        var client = new Client(ClientTypes.Spa, clientId, clientId);
        SetProperty(client, nameof(Client.Enabled), enabled);
        SetProperty(client, nameof(Client.AllowOfflineAccess), allowOfflineAccess);
        SetProperty(client, nameof(Client.AbsoluteRefreshTokenLifetime), absoluteRefreshTokenSeconds);
        SetProperty(client, nameof(Client.RefreshTokenExpiration), (int)refreshTokenExpiration);
        _db.Context.Set<Client>().Add(client);
        _db.Context.SaveChanges();
    }

    static void SetProperty<T>(T target, string propertyName, object value) where T : class =>
        typeof(T).GetProperty(propertyName)!.SetValue(target, value);

    /// <summary>读客户端寿命的查询（只有它会带上 AllowOfflineAccess 列）在 <see cref="Fail"/> 为 true 时一律失败，其余查询照常</summary>
    sealed class ClientQueryGate : DbCommandInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Fail && command.CommandText.Contains("AllowOfflineAccess", StringComparison.Ordinal))
                throw new InvalidOperationException("simulated client query failure");

            return new(result);
        }
    }

    public void Dispose() => _db.Dispose();
}
