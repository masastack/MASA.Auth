// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Service.Admin.Services;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Enums;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 在线用户会话模型的语义测试（auth.PersistedGrant 为会话事实源）：
/// 1. 会话分组：Web（sid 非空）按 (sid, clientId) 组；App（sid 为空）按 (sub, clientId) 组并并入已消费旧行；
///    sso_session 门户行独立成组并以固定名称 "SSO 门户" 展示；
/// 2. 活跃时间：IS4 轮换**复用同一个 RefreshToken 对象**、落库沿用原 CreationTime，
///    所以同族所有行的 CreationTime 恒等于登录时刻，真正的续期时刻在已消费旧行的 ConsumedTime 上。
///    夹具按这个真实形态构造（同族 CreationTime 相同、仅 ConsumedTime 不同），
///    否则"取 MAX(CreationTime)"这类错误实现会被测成绿的；
/// 3. 存活过滤：Expiration 过期的行不计入；整组都已消费（续期链已死）不展示；
///    没有"在线/离线"判定：闲置很久但仍有存活行的用户照常出现，只按最近续期排序；
/// 4. 踢人粒度：单 grantKey / sid+client / sid / 全部（均限定 SubjectId）；
///    所有分支都保留 user_consent；单独的 ClientId 无效（400 / 不匹配任何行）；
/// 5. 踢人的派生结果：水位线 sid 集合（<see cref="OnlineUserService.GetWatermarkSessionIds"/>）、
///    backchannel 通知目标（<see cref="OnlineUserService.BuildKickTargets"/>，按 sid 拆分）。
/// </summary>
public class OnlineUserSessionTests : IAsyncLifetime
{
    readonly SqliteAuthDb _db;

    public OnlineUserSessionTests()
    {
        _db = new SqliteAuthDb();
    }

    static readonly DateTime Now = new(2026, 11, 12, 8, 0, 0, DateTimeKind.Utc);
    static readonly string SubA = "11111111-1111-1111-1111-111111111111";
    static readonly string SubB = "22222222-2222-2222-2222-222222222222";
    static readonly string SubX = "33333333-3333-3333-3333-333333333333";
    static readonly string SubY = "44444444-4444-4444-4444-444444444444";

    async Task SeedAsync()
    {
        var grants = _db.Context.Set<PersistedGrant>();
        var loginAt = Now.AddHours(-2);
        grants.AddRange(
            // sub-A：浏览器 sid-1 登录 webapp 后每小时续期一次，共三代行。
            // IS4 真实形态：三行 CreationTime 全部等于登录时刻，只有 ConsumedTime 不同
            Row("rt-old", "refresh_token", SubA, "webapp", "sid-1", loginAt, Now.AddDays(10), consumed: Now.AddMinutes(-40)),
            Row("rt-a1", "refresh_token", SubA, "webapp", "sid-1", loginAt, Now.AddDays(10), consumed: Now.AddMinutes(-30)),
            Row("rt-a2", "refresh_token", SubA, "webapp", "sid-1", loginAt, Now.AddDays(10)),
            // sub-A：同一浏览器会话下的另一个客户端，从未续期 → 最近续期退化为登录时刻
            Row("rt-a3", "refresh_token", SubA, "webapp2", "sid-1", loginAt, Now.AddDays(10)),
            // sub-A：门户会话行（记住我 30 天），CreationTime 只在登录时写一次
            Row("sso-session:a:sid-1", OnlineUserConsts.PortalSessionType, SubA, OnlineUserConsts.PortalSessionType, "sid-1", loginAt, Now.AddDays(30)),
            // sub-A：App（ROPC，无 sid）
            Row("rt-a4", "refresh_token", SubA, "app1", null, Now.AddMinutes(-10), Now.AddDays(10)),
            // sub-A：授权同意（用户对 webapp 的 consent）不是会话：不进在线列表，踢人时也必须保留
            Row("consent-a1", OnlineUserConsts.UserConsentType, SubA, "webapp", null, Now.AddDays(-5), Now.AddDays(60)),
            // sub-B：10 小时前登录且从未续期 → 闲置很久，但仍有存活行，照常出现在列表里（没有在线阈值）
            Row("rt-b1", "refresh_token", SubB, "app1", null, Now.AddHours(-10), Now.AddDays(10)),
            // sub-B：已过期的行不计入
            Row("rt-b2", "refresh_token", SubB, "app1", null, Now.AddHours(-20), Now.AddHours(-15)));
        _db.Context.Set<Client>().Add(new Client(ClientTypes.Web, "webapp", "Web 应用"));
        _db.Context.Set<Client>().Add(new Client(ClientTypes.Native, "app1", "手机 App"));
        await _db.Context.SaveChangesAsync();
    }

    static PersistedGrant Row(string key, string type, string sub, string client, string? sid, DateTime creation, DateTime expiration, DateTime? consumed = null)
    {
        // Masa 实体属性为 private set，测试里经反射赋值
        var grant = new PersistedGrant();
        Set(grant, nameof(PersistedGrant.Key), key);
        Set(grant, nameof(PersistedGrant.Type), type);
        Set(grant, nameof(PersistedGrant.SubjectId), sub);
        Set(grant, nameof(PersistedGrant.ClientId), client);
        Set(grant, nameof(PersistedGrant.SessionId), sid ?? (type == "refresh_token" && client == "app1" ? "app:" + sub : null));
        Set(grant, nameof(PersistedGrant.CreationTime), creation);
        Set(grant, nameof(PersistedGrant.Expiration), expiration);
        Set(grant, nameof(PersistedGrant.ConsumedTime), consumed);
        Set(grant, nameof(PersistedGrant.Data), "{}");
        return grant;
    }

    static void Set<T>(T target, string propertyName, object? value) where T : class =>
        typeof(T).GetProperty(propertyName)!.SetValue(target, value);

    [Fact]
    public async Task SameAppDevices_ListAndRevokeByLoginAcrossRotation()
    {
        using var db = new SqliteAuthDb();
        var grants = db.Context.Set<PersistedGrant>();
        var first = Row("old", "refresh_token", SubX, "mobile", "app:first", Now, Now.AddDays(1));
        Set(first, nameof(PersistedGrant.Description), "masa-device:OkHttp · Android");
        grants.AddRange(first, Row("other", "refresh_token", SubX, "mobile", "app:second", Now, Now.AddDays(1)));
        await db.Context.SaveChangesAsync();

        var sessions = Assert.Single(await BuildWithAsync(db)).Sessions;
        Assert.Equal(2, sessions.Count);
        var selected = sessions.Single(s => s.DeviceSummary == "OkHttp · Android");
        Assert.Equal("App", selected.Channel);
        Set(first, nameof(PersistedGrant.ConsumedTime), Now);
        grants.Add(Row("rotated", "refresh_token", SubX, "mobile", "app:first", Now, Now.AddDays(1)));
        await db.Context.SaveChangesAsync();

        await OnlineUserService.FilterForKick(grants, new KickOnlineUserModel(SubX, SessionId: selected.SessionId)).ExecuteDeleteAsync();
        Assert.Equal("app:second", Assert.Single(Assert.Single(await BuildWithAsync(db)).Sessions).SessionId);
    }

    [Fact]
    public async Task Sessions_AreGrouped_WithChannel()
    {
        var users = await BuildAsync();

        var userA = users.Single(u => u.UserId == Guid.Parse(SubA));
        Assert.Equal(4, userA.Sessions.Count); // web:webapp / web:webapp2 / web:门户 / app:app1
        // 会话数是**会话组数**（sid 去重）：sid-1 下的门户行与两个客户端合为 1，再加一次 App 登录
        Assert.Equal(2, userA.SessionCount);

        var portalSession = userA.Sessions.Single(s => s.ClientName == "SSO 门户");
        Assert.Equal(OnlineUserConsts.ChannelWeb, portalSession.Channel);
        Assert.Equal("sid-1", portalSession.SessionId);
        Assert.True(portalSession.IsPortal);
        Assert.Single(userA.Sessions, s => s.IsPortal); // 其余会话都不是门户行

        var webApp = userA.Sessions.Single(s => s.ClientId == "webapp");
        Assert.Equal("Web 应用", webApp.ClientName);
        Assert.False(webApp.IsPortal);
        Assert.Equal(ClientTypes.Web, webApp.ClientType);
        Assert.Equal(OnlineUserConsts.ChannelWeb, webApp.Channel);
        // 三代行共享登录时刻：LoginTime 是登录时间，不是"窗口起点"
        Assert.Equal(Now.AddHours(-2), webApp.LoginTime);
        // 最近续期来自已消费旧行的 ConsumedTime（-30min），不是 MAX(CreationTime)（-2h）
        Assert.Equal(Now.AddMinutes(-30), webApp.LastRenewedAt);

        // 从未续期的会话：最近续期退化为 CreationTime（登录时刻）
        var neverRenewed = userA.Sessions.Single(s => s.ClientId == "webapp2");
        Assert.Equal(Now.AddHours(-2), neverRenewed.LoginTime);
        Assert.Equal(Now.AddHours(-2), neverRenewed.LastRenewedAt);

        var app1 = userA.Sessions.Single(s => s.ClientId == "app1");
        Assert.Equal("手机 App", app1.ClientName);
        Assert.Equal(ClientTypes.Native, app1.ClientType);
        Assert.Equal(OnlineUserConsts.ChannelApp, app1.Channel);
        Assert.Equal("app:" + SubA, app1.SessionId);
        Assert.False(app1.IsPortal);

        // 闲置很久（10 小时前登录、从未续期）的用户照常列出：没有在线阈值，只看有没有存活会话
        var userB = users.Single(u => u.UserId == Guid.Parse(SubB));
        Assert.Single(userB.Sessions); // 过期行不计入
        Assert.Equal(1, userB.SessionCount);
        // 排序：最近续期者优先
        Assert.Equal(userA.UserId, users[0].UserId);
    }

    [Fact]
    public async Task SessionCount_IsOneForASingleLoginEvenWithPortalRowAndOneClient()
    {
        // 用户看到的那个场景（截图）：一次登录 = 门户行 + 一个客户端的 refresh_token 行。
        // 明细是 2 行，但这是**一个**浏览器会话，会话数必须是 1，与弹窗里「浏览器会话 (1)」一致。
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddMinutes(-3), Now.AddDays(30)),
            Row("rt-x", "refresh_token", SubX, "webapp", "sid-x", Now.AddMinutes(-3), Now.AddDays(10)));
        db.Context.Set<Client>().Add(new Client(ClientTypes.Web, "webapp", "Web 应用"));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));

        Assert.Equal(1, user.SessionCount);
        Assert.Equal(2, user.Sessions.Count); // 明细不变：门户行 + 客户端行
    }

    [Fact]
    public async Task SessionCount_CountsBrowserSessionsNotClientRows()
    {
        // 同一 sid 下 3 个客户端：明细 4 行（门户 + 3 客户端），会话数仍是 1
        using var db = new SqliteAuthDb();
        var grants = db.Context.Set<PersistedGrant>();
        grants.AddRange(
            Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddMinutes(-3), Now.AddDays(30)),
            Row("rt-x-1", "refresh_token", SubX, "app1", "sid-x", Now.AddMinutes(-3), Now.AddDays(10)),
            Row("rt-x-2", "refresh_token", SubX, "app2", "sid-x", Now.AddMinutes(-3), Now.AddDays(10)),
            Row("rt-x-3", "refresh_token", SubX, "app3", "sid-x", Now.AddMinutes(-3), Now.AddDays(10)));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));

        Assert.Equal(1, user.SessionCount);
        Assert.Equal(4, user.Sessions.Count);
    }

    [Fact]
    public async Task SessionCount_IsOneForAPortalOnlyUser()
    {
        // 只登门户、没有进入任何带 offline_access 的客户端：门户行是唯一记录，会话数 1（不能变成 0）
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().Add(
            Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddMinutes(-3), Now.AddDays(30)));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));

        Assert.Equal(1, user.SessionCount);
        Assert.Equal(1, user.Sessions.Count);
        Assert.True(Assert.Single(user.Sessions).IsPortal);
    }

    [Fact]
    public async Task SessionCount_AddsUpSeparateBrowsersAndAppLogins()
    {
        // 两个浏览器各登录一个客户端 + 两次 App 登录（各自独立的 app: sid）→ 4 个会话
        using var db = new SqliteAuthDb();
        var grants = db.Context.Set<PersistedGrant>();
        grants.AddRange(
            Row("sso-session:x:sid-1", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-1", Now.AddMinutes(-9), Now.AddDays(30)),
            Row("rt-x-w1", "refresh_token", SubX, "webapp", "sid-1", Now.AddMinutes(-9), Now.AddDays(10)),
            Row("sso-session:x:sid-2", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-2", Now.AddMinutes(-7), Now.AddDays(30)),
            Row("rt-x-w2", "refresh_token", SubX, "webapp", "sid-2", Now.AddMinutes(-7), Now.AddDays(10)),
            Row("rt-x-a1", "refresh_token", SubX, "app1", "app:first", Now.AddMinutes(-5), Now.AddDays(10)),
            Row("rt-x-a2", "refresh_token", SubX, "app1", "app:second", Now.AddMinutes(-4), Now.AddDays(10)));
        db.Context.Set<Client>().Add(new Client(ClientTypes.Web, "webapp", "Web 应用"));
        db.Context.Set<Client>().Add(new Client(ClientTypes.Native, "app1", "手机 App"));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));

        Assert.Equal(4, user.SessionCount); // 2 个浏览器 + 2 次 App 登录
        Assert.Equal(6, user.Sessions.Count); // 明细：2 门户 + 2 浏览器客户端 + 2 App
    }

    [Fact]
    public async Task LongSession_RenewedHourly_ReportsLatestRenewal_NotLoginTime()
    {
        // 回归用例：8 小时前登录、此后每小时轮换一次。
        // 同族所有行 CreationTime 都是登录时刻（IS4 真实形态），只有 ConsumedTime 逐小时推进。
        // 旧实现取 MAX(CreationTime) 会把"最近续期"算成 8 小时前的登录时刻。
        using var db = new SqliteAuthDb();
        var loginAt = Now.AddHours(-8);
        var grants = db.Context.Set<PersistedGrant>();
        var rows = new List<PersistedGrant>();
        for (var hour = 1; hour <= 7; hour++)
        {
            // 每次轮换：旧行被打上 ConsumedTime，新行未消费
            rows.Add(Row($"rt-x{hour}", "refresh_token", SubX, "app1", null, loginAt, Now.AddDays(10), consumed: loginAt.AddHours(hour)));
        }
        rows.Add(Row("rt-x-alive", "refresh_token", SubX, "app1", null, loginAt, Now.AddDays(10)));
        grants.AddRange(rows);
        await db.Context.SaveChangesAsync();

        var users = await BuildWithAsync(db);
        var user = Assert.Single(users);

        Assert.Equal(Now.AddHours(-1), user.Sessions.Single().LastRenewedAt); // 最后一次续期在 1 小时前
        Assert.Equal(loginAt, user.Sessions.Single().LoginTime);
    }

    [Fact]
    public async Task FullyConsumedChain_IsNotShown()
    {
        // 续期链已终结（例如被顶号/踢人后残留）：所有行都已消费，没有可用的 refresh_token。
        // 这些行只是历史活跃记录，不能作为会话展示。
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("rt-y1", "refresh_token", SubY, "app1", null, Now.AddHours(-3), Now.AddDays(10), consumed: Now.AddHours(-2)),
            Row("rt-y2", "refresh_token", SubY, "app1", null, Now.AddHours(-3), Now.AddDays(10), consumed: Now.AddMinutes(-5)));
        await db.Context.SaveChangesAsync();

        Assert.Empty(await BuildWithAsync(db));
    }

    [Fact]
    public async Task DeadChain_IsNotShown_AndItsRecentActivityDoesNotLeakIntoLiveSessions()
    {
        // 边界：已终结的续期链（所有行都已消费）带着很新的 ConsumedTime，不能影响存活会话的展示。
        // sub-Y 的 webapp 链 1 分钟前刚被终结，只剩 10 小时前登录的门户行——
        // 列表里只有门户会话，它的最近续期就是 10 小时前的登录时刻，而不是死链的 1 分钟前。
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("rt-y-dead", "refresh_token", SubY, "webapp", "sid-y", Now.AddHours(-10), Now.AddDays(10), consumed: Now.AddMinutes(-1)),
            Row("sso-session:y:sid-y", OnlineUserConsts.PortalSessionType, SubY, OnlineUserConsts.PortalSessionType, "sid-y", Now.AddHours(-10), Now.AddDays(30)));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));
        // 只剩门户会话（webapp 链已终态，不展示）
        var portalOnly = user.Sessions.Single();
        Assert.True(portalOnly.IsPortal);
        Assert.Equal(Now.AddHours(-10), portalOnly.LastRenewedAt);
    }

    [Fact]
    public async Task IsPortal_FollowsGrantType_NotTheClientIdPlaceholder()
    {
        // 门户行的 ClientId 只是占位值，识别依据是行类型（sso_session）。两个方向都要锚定：
        // 占位值换成别的字符串，仍是门户行；ClientId 恰好等于门户行常用值的 refresh_token 行，不是门户行。
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, "any-placeholder", "sid-x", Now.AddMinutes(-5), Now.AddDays(30)),
            Row("rt-x1", "refresh_token", SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddMinutes(-5), Now.AddDays(10)));
        await db.Context.SaveChangesAsync();

        var user = Assert.Single(await BuildWithAsync(db));

        var portal = user.Sessions.Single(s => s.ClientId == "any-placeholder");
        Assert.True(portal.IsPortal);
        Assert.Equal("SSO 门户", portal.ClientName);

        var lookalike = user.Sessions.Single(s => s.ClientId == OnlineUserConsts.PortalSessionType);
        Assert.False(lookalike.IsPortal);
        Assert.NotEqual("SSO 门户", lookalike.ClientName);
    }

    [Fact]
    public async Task IdleUsers_AreStillListed_BecauseThereIsNoOnlineThreshold()
    {
        // 不再有"在线/离线"判定：sub-B 10 小时前登录后从未续期，只要还有存活会话就照常列出，
        // 排在最近续期的 sub-A 之后（排序是活跃度唯一的体现）
        var users = await BuildAsync();

        Assert.Equal(
            new[] { SubA, SubB }.Select(Guid.Parse).ToArray(),
            users.Select(u => u.UserId).ToArray());
    }

    [Fact]
    public async Task CandidateSelection_IsPushedDownAsDistinctSubjects_NotAFullTableGroupBy()
    {
        // 候选用户只取 DISTINCT SubjectId，不再对整张 PersistedGrant 做 GROUP BY 聚合回传"每个有 grant 的用户一行"。
        // 这个接口常被前端轮询，闲置 grant（默认保留 30 天）长期留在表里，聚合会让开销随闲置量增长
        var commands = new CommandCapture();
        using var db = new SqliteAuthDb(commands);
        var idle = Enumerable.Range(0, 30).Select(i =>
            Row($"rt-idle-{i}", "refresh_token", Guid.NewGuid().ToString(), "app1", null, Now.AddHours(-10), Now.AddDays(10)));
        db.Context.Set<PersistedGrant>().AddRange(idle.Append(
            Row("rt-online", "refresh_token", SubA, "app1", null, Now.AddMinutes(-5), Now.AddDays(10))));
        await db.Context.SaveChangesAsync();
        commands.Clear();

        var users = await BuildWithAsync(db);

        Assert.All(commands.Statements, sql => Assert.DoesNotContain("GROUP BY", sql, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(commands.Statements, sql => sql.Contains("DISTINCT", StringComparison.OrdinalIgnoreCase));
        // 所有有存活会话的用户都在列表里（含 30 个闲置的）
        Assert.Equal(31, users.Count);
        Assert.Equal(Guid.Parse(SubA), users[0].UserId); // 最近续期者排第一
    }

    [Fact]
    public async Task Results_AreOrderedByLiveSessionLastRenewal_WithStableTieBreak()
    {
        // 候选集来自 DISTINCT 查询、没有固有顺序，排序必须由内存里的"存活会话最近续期"决定，并且稳定
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("rt-1", "refresh_token", SubB, "app1", null, Now.AddMinutes(-50), Now.AddDays(10)),
            Row("rt-2", "refresh_token", SubX, "app1", null, Now.AddMinutes(-5), Now.AddDays(10)),
            Row("rt-3", "refresh_token", SubA, "app1", null, Now.AddMinutes(-20), Now.AddDays(10)),
            Row("rt-4", "refresh_token", SubY, "app1", null, Now.AddMinutes(-20), Now.AddDays(10))); // 与 SubA 并列
        await db.Context.SaveChangesAsync();

        var users = await BuildWithAsync(db);

        Assert.Equal(
            new[] { SubX, SubA, SubY, SubB }.Select(Guid.Parse).ToArray(),
            users.Select(u => u.UserId).ToArray());
    }

    [Fact]
    public async Task NonGuidSubject_IsIgnored_InsteadOfFailingTheWholeList()
    {
        // grant 表里的 SubjectId 是自由字符串。此前候选用户在复核之前就 Guid.Parse，遇到非 GUID 的 subject 整个列表 500
        using var db = new SqliteAuthDb();
        db.Context.Set<PersistedGrant>().AddRange(
            Row("rt-legacy", "refresh_token", "not-a-guid", "app1", null, Now.AddMinutes(-5), Now.AddDays(10)),
            Row("rt-a", "refresh_token", SubA, "app1", null, Now.AddMinutes(-10), Now.AddDays(10)));
        await db.Context.SaveChangesAsync();

        var users = await BuildWithAsync(db);

        Assert.Equal(Guid.Parse(SubA), Assert.Single(users).UserId);
    }

    [Fact]
    public async Task LoginIp_IsSplitFromTheDeviceLabel_ForPortalWebAndAppSessions()
    {
        // 登录 IP 与设备标签共用 Description 列：门户行写一份，同 sid 下各客户端的会话沿用它；App 行（无门户行）自带一份
        using var db = new SqliteAuthDb();
        var portal = Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddHours(-1), Now.AddDays(30));
        Set(portal, nameof(PersistedGrant.Description), "masa-device:Chrome · Windows|203.0.113.7");
        var webClient = Row("rt-x-web", "refresh_token", SubX, "webapp", "sid-x", Now.AddHours(-1), Now.AddDays(10));
        var app = Row("rt-x-app", "refresh_token", SubX, "app1", null, Now.AddMinutes(-5), Now.AddDays(10));
        Set(app, nameof(PersistedGrant.Description), "masa-device:|2001:db8::1"); // 没有可识别的标签，只有 IP
        db.Context.Set<PersistedGrant>().AddRange(portal, webClient, app);
        await db.Context.SaveChangesAsync();

        var sessions = Assert.Single(await BuildWithAsync(db)).Sessions;

        var portalSession = sessions.Single(s => s.IsPortal);
        Assert.Equal("Chrome · Windows", portalSession.DeviceSummary);
        Assert.Equal("203.0.113.7", portalSession.LoginIp);
        var web = sessions.Single(s => s.ClientId == "webapp");
        Assert.Equal("Chrome · Windows", web.DeviceSummary);
        Assert.Equal("203.0.113.7", web.LoginIp);
        var appSession = sessions.Single(s => s.ClientId == "app1");
        Assert.Null(appSession.DeviceSummary);
        Assert.Equal("2001:db8::1", appSession.LoginIp);
    }

    [Fact]
    public async Task LoginIp_LegacyRowsWithoutIp_KeepTheirLabel_AndHaveNoIp()
    {
        // 升级前落库的行只写了标签（不带 '|'）：标签照旧显示，LoginIp 为空，不能因为新格式而丢标签
        using var db = new SqliteAuthDb();
        var portal = Row("sso-session:x:sid-x", OnlineUserConsts.PortalSessionType, SubX, OnlineUserConsts.PortalSessionType, "sid-x", Now.AddHours(-1), Now.AddDays(30));
        Set(portal, nameof(PersistedGrant.Description), "masa-device:Edge · Windows");
        var app = Row("rt-x-app", "refresh_token", SubX, "app1", null, Now.AddMinutes(-5), Now.AddDays(10));
        Set(app, nameof(PersistedGrant.Description), "masa-device:OkHttp · Android");
        db.Context.Set<PersistedGrant>().AddRange(portal, app);
        await db.Context.SaveChangesAsync();

        var sessions = Assert.Single(await BuildWithAsync(db)).Sessions;

        var portalSession = sessions.Single(s => s.IsPortal);
        Assert.Equal("Edge · Windows", portalSession.DeviceSummary);
        Assert.Null(portalSession.LoginIp);
        var appSession = sessions.Single(s => !s.IsPortal);
        Assert.Equal("OkHttp · Android", appSession.DeviceSummary);
        Assert.Null(appSession.LoginIp);
    }

    [Fact]
    public async Task LoginIp_RowsWithoutDeviceInformation_HaveNeitherLabelNorIp()
    {
        // 没有 Description、或 Description 不是设备描述（缺前缀）：两项都为空，也不会把残留内容当成 IP 回显
        using var db = new SqliteAuthDb();
        var noDescription = Row("rt-x-1", "refresh_token", SubX, "app1", null, Now.AddMinutes(-5), Now.AddDays(10));
        var foreign = Row("rt-y-1", "refresh_token", SubY, "app1", null, Now.AddMinutes(-6), Now.AddDays(10));
        Set(foreign, nameof(PersistedGrant.Description), "Chrome · Windows|203.0.113.7");
        db.Context.Set<PersistedGrant>().AddRange(noDescription, foreign);
        await db.Context.SaveChangesAsync();

        var users = await BuildWithAsync(db);

        Assert.Equal(2, users.Count);
        Assert.All(users.SelectMany(u => u.Sessions), s =>
        {
            Assert.Null(s.DeviceSummary);
            Assert.Null(s.LoginIp);
        });
    }

    [Fact]
    public async Task LoginIp_AfterRotation_ComesFromTheLiveRowAndKeepsTheLoginTimeValue()
    {
        // IS4 轮换沿用同一份 Description：续期不更新 IP，列表里始终是登录时刻的值
        using var db = new SqliteAuthDb();
        var consumed = Row("rt-old", "refresh_token", SubX, "app1", null, Now.AddHours(-3), Now.AddDays(10), consumed: Now.AddHours(-1));
        Set(consumed, nameof(PersistedGrant.Description), "masa-device:OkHttp · Android|198.51.100.4");
        var alive = Row("rt-new", "refresh_token", SubX, "app1", null, Now.AddHours(-3), Now.AddDays(10));
        Set(alive, nameof(PersistedGrant.Description), "masa-device:OkHttp · Android|198.51.100.4");
        db.Context.Set<PersistedGrant>().AddRange(consumed, alive);
        await db.Context.SaveChangesAsync();

        var session = Assert.Single(Assert.Single(await BuildWithAsync(db)).Sessions);

        Assert.Equal("198.51.100.4", session.LoginIp);
        Assert.Equal(Now.AddHours(-3), session.LoginTime);
    }

    [Fact]
    public void LoginIp_IsAnOptionalPayloadField_SoOlderPayloadsStillDeserialize()
    {
        // init 且可空：新字段随 JSON 输出；旧载荷（没有该字段）照常反序列化，字段为空
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var dto = new UserSessionDto("sid", "webapp", "Web", ClientTypes.Web, OnlineUserConsts.ChannelWeb, Now, Now, false)
        {
            DeviceSummary = "Chrome · Windows",
            LoginIp = "203.0.113.7"
        };

        var json = System.Text.Json.JsonSerializer.Serialize(dto, options);
        Assert.Contains("\"loginIp\":\"203.0.113.7\"", json);
        Assert.Equal("203.0.113.7", System.Text.Json.JsonSerializer.Deserialize<UserSessionDto>(json, options)!.LoginIp);

        var older = System.Text.Json.JsonSerializer.Serialize(new { dto.SessionId, dto.ClientId, dto.ClientName, dto.ClientType, dto.Channel, dto.LoginTime, dto.LastRenewedAt, dto.IsPortal, dto.DeviceSummary }, options);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<UserSessionDto>(older, options)!.LoginIp);
    }

    sealed class CommandCapture : DbCommandInterceptor
    {
        readonly List<string> _statements = new();

        public IReadOnlyList<string> Statements => _statements;

        public void Clear() => _statements.Clear();

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            _statements.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _statements.Add(command.CommandText);
            return new(result);
        }
    }

    [Fact]
    public async Task KickFilter_AppSession_DeletesSingleAppSession()
    {
        var query = _db.Context.Set<PersistedGrant>();
        var removed = await OnlineUserService.FilterForKick(query, new KickOnlineUserModel(SubA, SessionId: "app:" + SubA)).ToListAsync();
        var grant = Assert.Single(removed);
        Assert.Equal("rt-a4", grant.Key);
    }

    [Fact]
    public async Task KickFilter_SessionIdPlusClient_DeletesOnlyThatClient()
    {
        var query = _db.Context.Set<PersistedGrant>();
        var removed = await OnlineUserService.FilterForKick(query, new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "webapp")).ToListAsync();
        Assert.Equal(3, removed.Count); // rt-a1 + rt-a2 + 被轮换淘汰的 rt-old（同族整链删除），不含 webapp2 / 门户行
        Assert.All(removed, g => Assert.Equal("webapp", g.ClientId));
    }

    [Fact]
    public async Task KickFilter_SessionIdOnly_DeletesWholeBrowserSession()
    {
        var query = _db.Context.Set<PersistedGrant>();
        var removed = await OnlineUserService.FilterForKick(query, new KickOnlineUserModel(SubA, SessionId: "sid-1")).ToListAsync();
        // webapp 两代 + 淘汰行 + webapp2 + 门户行；不含 App 行
        Assert.Equal(5, removed.Count);
        Assert.DoesNotContain(removed, g => g.SessionId == null);
    }

    [Fact]
    public async Task KickFilter_KickAll_DeletesEverySessionRow_ButKeepsUserConsent()
    {
        var removed = await Kick(new KickOnlineUserModel(SubA, AllSessions: true));
        // rt-a1/a2/a3/a4 + 淘汰行 rt-old + 门户行；user_consent 保留
        Assert.Equal(6, removed.Count);
        Assert.DoesNotContain(removed, g => g.Type == OnlineUserConsts.UserConsentType);
        Assert.Contains(removed, g => g.Type == OnlineUserConsts.PortalSessionType);
    }

    [Fact]
    public async Task KickFilter_NeverCrossesSubject()
    {
        var removed = await Kick(new KickOnlineUserModel(SubB, SessionId: "sid-1"));
        Assert.Empty(removed); // sid-1 属于 sub-A
    }

    [Fact]
    public async Task KickFilter_ClientIdOnly_MatchesNothing_InsteadOfDegradingToKickAll()
    {
        var removed = await Kick(new KickOnlineUserModel(SubA, ClientId: "webapp"));
        Assert.Empty(removed);
    }

    [Fact]
    public async Task KickAll_ExecuteDelete_RemovesSessionRows_KeepsConsentAndOtherSubjects()
    {
        // 与 KickUserAsync 相同的删除方式：按同一过滤条件 ExecuteDelete（而非按快照主键删）
        var deleted = await OnlineUserService.FilterForKick(
            _db.Context.Set<PersistedGrant>(), new KickOnlineUserModel(SubA, AllSessions: true)).ExecuteDeleteAsync();
        Assert.Equal(6, deleted);

        var remaining = await _db.Context.Set<PersistedGrant>().AsNoTracking().Select(g => g.Key).ToListAsync();
        Assert.Equal(
            new[] { "consent-a1", "rt-b1", "rt-b2" },
            remaining.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task KickFilter_AlsoDeletesReferenceTokenRows()
    {
        // reference_token（AccessTokenType=Reference 客户端签发的 opaque AT）行随踢人一并删除：
        // 资源端走 introspection，下一次校验即 inactive——Reference 令牌"踢人即时 401"（见 docs/sso-online-user-kick.md 第 6 节）的依据就是这行删除。
        // FilterForKick 是排除式过滤（只排除 user_consent），新 grant 类型默认被删，对踢人更安全
        _db.Context.Set<PersistedGrant>().Add(
            Row("ref-a1", "reference_token", SubA, "secureapp", "sid-1", Now.AddMinutes(-5), Now.AddMinutes(55)));
        await _db.Context.SaveChangesAsync();

        var wholeSession = await Kick(new KickOnlineUserModel(SubA, SessionId: "sid-1"));
        Assert.Contains(wholeSession, g => g.Key == "ref-a1" && g.Type == "reference_token");

        var kickAll = await Kick(new KickOnlineUserModel(SubA, AllSessions: true));
        Assert.Contains(kickAll, g => g.Key == "ref-a1");

        // 踢 sid+client：reference 行属于该客户端会话，同样被删
        var singleClient = await Kick(new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "secureapp"));
        Assert.Contains(singleClient, g => g.Key == "ref-a1" && g.Type == "reference_token");
    }

    [Fact]
    public void ValidateKick_SubjectIdIsRequired()
    {
        Assert.NotNull(OnlineUserService.ValidateKick(new KickOnlineUserModel(" ")));
        Assert.NotNull(OnlineUserService.ValidateKick(new KickOnlineUserModel(string.Empty, SessionId: "sid-1")));
    }

    [Fact]
    public void ValidateKick_ClientIdWithoutSessionId_IsRejected()
    {
        Assert.NotNull(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA, ClientId: "webapp")));
    }

    [Fact]
    public void ValidateKick_AmbiguousOrMissingTarget_IsRejected()
    {
        Assert.NotNull(OnlineUserService.ValidateKick(
            new KickOnlineUserModel(SubA, SessionId: "sid-1", AllSessions: true)));
        Assert.NotNull(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA)));
    }

    [Fact]
    public async Task KickFilter_EveryBranch_KeepsUserConsent()
    {
        // "踢人不撤销授权同意"是承诺给用户的语义：不只"踢全部"分支要遵守。
        Assert.DoesNotContain(await Kick(new KickOnlineUserModel(SubA, AllSessions: true)), g => g.Type == OnlineUserConsts.UserConsentType);
        Assert.DoesNotContain(await Kick(new KickOnlineUserModel(SubA, SessionId: "sid-1")),
            g => g.Type == OnlineUserConsts.UserConsentType);
        Assert.DoesNotContain(await Kick(new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "webapp")),
            g => g.Type == OnlineUserConsts.UserConsentType);

        // 踢完再确认 consent 行仍在库里
        await OnlineUserService.FilterForKick(_db.Context.Set<PersistedGrant>(), new KickOnlineUserModel(SubA, AllSessions: true))
            .ExecuteDeleteAsync();
        var remaining = await _db.Context.Set<PersistedGrant>().AsNoTracking().Select(g => g.Type).ToListAsync();
        Assert.Contains(OnlineUserConsts.UserConsentType, remaining);
    }

    [Fact]
    public void ValidateKick_LegalCombinations_Pass()
    {
        Assert.Null(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA, AllSessions: true)));
        Assert.Null(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA, SessionId: "sid-1")));
        Assert.Null(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "webapp")));
        Assert.Null(OnlineUserService.ValidateKick(new KickOnlineUserModel(SubA, SessionId: "app:" + SubA)));
    }

    [Fact]
    public async Task WatermarkSessionIds_KickAll_IsEmpty_BecauseSubjectWatermarkCoversIt()
    {
        var model = new KickOnlineUserModel(SubA, AllSessions: true);
        Assert.True(OnlineUserService.IsKickAll(model));
        Assert.Empty(OnlineUserService.GetWatermarkSessionIds(model, await Kick(model)));
    }

    [Fact]
    public async Task WatermarkSessionIds_WholeBrowserSession_ContainsThatSid()
    {
        var model = new KickOnlineUserModel(SubA, SessionId: "sid-1");
        Assert.False(OnlineUserService.IsKickAll(model));
        var sids = OnlineUserService.GetWatermarkSessionIds(model, await Kick(model));
        Assert.Equal(new[] { "sid-1" }, sids);
    }

    [Fact]
    public async Task WatermarkSessionIds_SingleClientOfBrowser_DoesNotRejectPortalCookie()
    {
        var model = new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "webapp");
        Assert.Empty(OnlineUserService.GetWatermarkSessionIds(model, await Kick(model)));
    }

    [Fact]
    public async Task WatermarkSessionIds_SingleApp_MarksOnlyItsSession()
    {
        var app = new KickOnlineUserModel(SubA, SessionId: "app:" + SubA);
        Assert.Equal(app.SessionId, Assert.Single(OnlineUserService.GetWatermarkSessionIds(app, await Kick(app))));
    }

    [Fact]
    public async Task WatermarkSessionIds_DeletingPortalRowByKey_RejectsThatBrowser()
    {
        var model = new KickOnlineUserModel(SubA, "sid-1", OnlineUserConsts.PortalSessionType);
        var sids = OnlineUserService.GetWatermarkSessionIds(model, await Kick(model));
        Assert.Equal(new[] { "sid-1" }, sids);
    }

    [Fact]
    public async Task BuildKickTargets_KickAll_SplitsBySid_AndGroupsSidlessAppRowsTogether()
    {
        var targets = OnlineUserService.BuildKickTargets(await Kick(new KickOnlineUserModel(SubA, AllSessions: true)));

        Assert.Equal(2, targets.Count);
        var web = targets.Single(t => t.SessionId == "sid-1");
        Assert.Equal(new[] { "webapp", "webapp2" }, web.ClientIds.OrderBy(c => c, StringComparer.Ordinal).ToArray());
        var app = targets.Single(t => t.SessionId == "app:" + SubA);
        Assert.Equal(new[] { "app1" }, app.ClientIds);
    }

    [Fact]
    public async Task BuildKickTargets_SessionPlusClient_IsSingleTargetWithThatClient()
    {
        var targets = OnlineUserService.BuildKickTargets(
            await Kick(new KickOnlineUserModel(SubA, SessionId: "sid-1", ClientId: "webapp")));

        var target = Assert.Single(targets);
        Assert.Equal("sid-1", target.SessionId);
        Assert.Equal(new[] { "webapp" }, target.ClientIds);
    }

    [Fact]
    public async Task BuildKickTargets_PortalRowOnly_ProducesNoTarget()
    {
        // 门户行的 ClientId 只是占位值，不是真实客户端，不能发 backchannel
        var targets = OnlineUserService.BuildKickTargets(
            await Kick(new KickOnlineUserModel(SubA, "sid-1", OnlineUserConsts.PortalSessionType)));
        Assert.Empty(targets);
    }

    async Task<List<PersistedGrant>> Kick(KickOnlineUserModel model)
        => await OnlineUserService.FilterForKick(_db.Context.Set<PersistedGrant>().AsNoTracking(), model).ToListAsync();

    async Task<List<OnlineUserDto>> BuildAsync()
        => await BuildWithAsync(_db);

    async Task<List<OnlineUserDto>> BuildWithAsync(SqliteAuthDb db)
    {
        var eventBus = StubProxy.Create<IEventBus>((method, args) =>
        {
            if (method.Name == "PublishAsync" && args?[0] is UserPortraitsQuery portraits)
            {
                portraits.Result = new List<UserModel>
                {
                    new() { Id = Guid.Parse(SubA), Account = "alice", DisplayName = "Alice", Avatar = "https://a/avatar.png" },
                    new() { Id = Guid.Parse(SubB), Account = "bob", DisplayName = "Bob", Avatar = "" }
                };
                return (true, Task.CompletedTask);
            }
            return (false, null);
        });

        return await OnlineUserService.BuildOnlineUsersAsync(db.Context, db.Context, eventBus, Now);
    }

    public Task InitializeAsync() => SeedAsync();
    public Task DisposeAsync()
    {
        _db.Dispose();
        return Task.CompletedTask;
    }
}
