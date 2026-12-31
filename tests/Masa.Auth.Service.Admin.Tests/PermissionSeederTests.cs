// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using System.Text.RegularExpressions;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.Domain.Permissions.Repositories;
using Masa.Auth.Domain.Subjects.Events;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.Service.Admin.Application.Permissions;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;
using Masa.Auth.Service.Admin.Domain.Subjects.Services;
using Masa.Auth.Service.Admin.Infrastructure.Authorization;
using Masa.Auth.Service.Admin.Infrastructure.Extensions;
using Masa.Auth.Service.Admin.Infrastructure.Seeding;
using Masa.Auth.Service.Admin.Services;
using Masa.BuildingBlocks.Caching;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Masa.Contrib.StackSdks.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 权限播种器：首次播种、存量库补齐、并发重试走同一个入口，这里用真实目录 + SQLite 验证。
/// 本机只能验证 FK 排序和幂等；PostgreSQL / SQL Server 的唯一索引冲突用拦截器模拟（见 <see cref="SaveChangesProbe"/>）。
/// 不满足这些约束的后果都是静默的：接口权限码在库里找不到对应的行，所有人（含内置 admin）调用都会得到 403。
/// </summary>
public class PermissionSeederTests
{
    static readonly string AuthSystem = MasaStackProject.Auth.Name;

    static string WebIdOf(MasaStackProject project) => $"{project.Name}-web-id";

    static string ServiceIdOf(MasaStackProject project) => $"{project.Name}-service-id";

    static IReadOnlyList<PermissionSystemSpec> Catalog() => PermissionCatalog.Build(WebIdOf, ServiceIdOf);

    static IReadOnlyList<PermissionSystemSpec> OnlySystem(MasaStackProject project) =>
        Catalog().Where(system => system.SystemId == project.Name).ToList();

    static int NodeCount(IEnumerable<PermissionSystemSpec> systems) =>
        systems.Sum(system => system.Walk().Count());

    static int BindingCount(IEnumerable<PermissionSystemSpec> systems) =>
        systems.Sum(system => system.Walk().Sum(node => node.Spec.BindsApis.Count));

    static Task<List<Permission>> AllPermissionsAsync(AuthDbContext context) =>
        context.Set<Permission>().AsNoTracking().ToListAsync();

    static Permission AuthRow(IEnumerable<Permission> rows, string code) =>
        Assert.Single(rows, p => p.SystemId == AuthSystem && p.Code == code);

    static async Task<List<(Guid ElementId, Guid ApiId)>> BindingsAsync(AuthDbContext context) =>
        (await context.Set<PermissionRelation>().AsNoTracking()
            .Select(r => new { r.LeadingPermissionId, r.AffiliationPermissionId }).ToListAsync())
        .Select(r => (r.LeadingPermissionId, r.AffiliationPermissionId)).ToList();

    static Task<bool> IsBoundAsync(AuthDbContext context, Guid elementId, Guid apiId) =>
        context.Set<PermissionRelation>().AsNoTracking()
            .AnyAsync(r => r.LeadingPermissionId == elementId && r.AffiliationPermissionId == apiId);

    /// <summary>
    /// 绕过软删除直接删行（连同这些行的绑定），模拟"这些行不在库里"。父级和它的子级可以一起列出来（最多两层）。
    /// </summary>
    static async Task HardDeleteAsync(AuthDbContext context, string systemId, params string[] codes)
    {
        var ids = await context.Set<Permission>().AsNoTracking()
            .Where(p => p.SystemId == systemId && codes.Contains(p.Code))
            .Select(p => p.Id).ToListAsync();
        Assert.Equal(codes.Length, ids.Count);

        await context.Set<PermissionRelation>()
            .Where(r => ids.Contains(r.LeadingPermissionId) || ids.Contains(r.AffiliationPermissionId))
            .ExecuteDeleteAsync();
        // FK 是即时检查的：先删子级，再删父级
        await context.Set<Permission>().Where(p => ids.Contains(p.Id) && p.ParentId != null).ExecuteDeleteAsync();
        await context.Set<Permission>().Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>管理员在权限页改了名字。</summary>
    static async Task AdminRenameAsync(AuthDbContext context, string systemId, string code, string newName)
    {
        var permission = await context.Set<Permission>().SingleAsync(p => p.SystemId == systemId && p.Code == code);
        permission.Update(permission.AppId, newName, permission.Code, permission.Url, permission.Icon,
            permission.Type, permission.Description, permission.Order, permission.Enabled, permission.Legend);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>升级前已初始化过的库：Auth 里有 user 菜单和 team 的 Api，没有踢人、模拟登录的权限，也没有 team 菜单。</summary>
    static async Task<Permission> SeedLegacyAuthRowsAsync(AuthDbContext context)
    {
        var userMenu = new Permission(Guid.NewGuid(), AuthSystem, WebIdOf(MasaStackProject.Auth), "User", "user", "User", "mdi-account-circle", 1, PermissionTypes.Menu);
        var teamAddApi = new Permission(Guid.NewGuid(), AuthSystem, ServiceIdOf(MasaStackProject.Auth), "TeamAdd", ElementPermissionCodes.ApiTeamAdd, "", "", 1, PermissionTypes.Api);
        context.Set<Permission>().AddRange(userMenu, teamAddApi);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return userMenu;
    }

    // ---------- 首次播种 ----------

    [Fact]
    public async Task FreshDatabase_CreatesEveryCatalogRow_WithTheDeclaredParentsAndBindings()
    {
        var probe = new SaveChangesProbe();
        using var db = new SqliteAuthDb(probe);
        var catalog = Catalog();

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(NodeCount(catalog), result.PermissionsAdded);
        Assert.Equal(BindingCount(catalog), result.RelationsAdded);
        // 所有系统在一次 SaveChanges 里原子写入
        Assert.Equal(1, probe.Saves);

        var rows = await AllPermissionsAsync(db.Context);
        Assert.Equal(NodeCount(catalog), rows.Count);
        foreach (var system in catalog)
        {
            foreach (var (spec, parent) in system.Walk())
            {
                var row = Assert.Single(rows, p => p.SystemId == system.SystemId && p.AppId == spec.AppId && p.Code == spec.Code);
                Assert.Equal(spec.Name, row.Name);
                Assert.Equal(spec.Url, row.Url);
                Assert.Equal(spec.Icon, row.Icon);
                Assert.Equal(spec.Order, row.Order);
                Assert.Equal(spec.Type, row.Type);
                Assert.True(row.Enabled);

                var expectedParentId = parent == null
                    ? (Guid?)null
                    : Assert.Single(rows, p => p.SystemId == system.SystemId && p.AppId == parent.AppId && p.Code == parent.Code).Id;
                Assert.Equal(expectedParentId, row.ParentId);
            }
        }

        var expectedBindings = catalog.SelectMany(system => system.Walk())
            .SelectMany(node => node.Spec.BindsApis.Select(api => (Element: node.Spec.Code, Api: api.Code)))
            .Order().ToList();
        var actualBindings = (await BindingsAsync(db.Context))
            .Select(pair => (Element: rows.Single(p => p.Id == pair.ElementId).Code, Api: rows.Single(p => p.Id == pair.ApiId).Code))
            .Order().ToList();
        Assert.Equal(expectedBindings, actualBindings);
    }

    [Fact]
    public async Task RunningTwice_TheSecondRunIsANoOp_WithoutEvenSaving()
    {
        var probe = new SaveChangesProbe();
        using var db = new SqliteAuthDb(probe);
        var catalog = Catalog();

        var first = await PermissionSeeder.EnsureAsync(db.Context, catalog);
        var savesAfterFirst = probe.Saves;
        var rowsAfterFirst = await db.Context.Set<Permission>().CountAsync();
        var relationsAfterFirst = await db.Context.Set<PermissionRelation>().CountAsync();
        db.Context.ChangeTracker.Clear();

        // 重复启动：第二次什么都不该再加，连 SaveChanges 都不该发生
        var second = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.True(first.Changed);
        Assert.False(second.Changed);
        Assert.Equal(savesAfterFirst, probe.Saves);
        Assert.Equal(rowsAfterFirst, await db.Context.Set<Permission>().CountAsync());
        Assert.Equal(relationsAfterFirst, await db.Context.Set<PermissionRelation>().CountAsync());
    }

    // ---------- 已初始化的库：只补代码依赖的行 ----------

    [Fact]
    public async Task ExistingDatabase_RestoresOnlyTheMissingEnsuredRows_AndKeepsWhatTheAdministratorChanged()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, catalog);
        db.Context.ChangeTracker.Clear();

        // 模拟升级前的库：没有后来新增的 7 行（在线用户菜单、查看/踢人 Element/Api、模拟登录 Element/Api）及它们的绑定；
        // 管理员还改过一个菜单的名字
        await HardDeleteAsync(db.Context, AuthSystem,
            "onlineUser", ElementPermissionCodes.OnlineUserKick, ElementPermissionCodes.ApiOnlineUserKick,
            ElementPermissionCodes.OnlineUserView, ElementPermissionCodes.ApiOnlineUserView,
            ElementPermissionCodes.UserImpersonate, ElementPermissionCodes.ApiUserImpersonate);
        await AdminRenameAsync(db.Context, AuthSystem, "role", "Renamed by the administrator");
        var before = await AllPermissionsAsync(db.Context);
        Assert.Equal(NodeCount(catalog) - 7, before.Count);

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(7, result.PermissionsAdded);
        Assert.Equal(3, result.RelationsAdded);
        var after = await AllPermissionsAsync(db.Context);
        Assert.Equal(NodeCount(catalog), after.Count);
        // 已有的行原样保留（Id 不变），管理员改过的名字不会被目录还原
        Assert.True(before.Select(p => p.Id).ToHashSet().IsSubsetOf(after.Select(p => p.Id)));
        Assert.Equal("Renamed by the administrator", AuthRow(after, "role").Name);
        // 新补的行接在父级上：踢人 Element 在新补的菜单下，模拟登录 Element 在库里原有的 user 菜单下
        Assert.Equal(AuthRow(after, "onlineUser").Id, AuthRow(after, ElementPermissionCodes.OnlineUserKick).ParentId);
        Assert.Equal(AuthRow(before, "user").Id, AuthRow(after, ElementPermissionCodes.UserImpersonate).ParentId);
        Assert.True(await IsBoundAsync(db.Context,
            AuthRow(after, ElementPermissionCodes.OnlineUserKick).Id, AuthRow(after, ElementPermissionCodes.ApiOnlineUserKick).Id));
        Assert.Equal(AuthRow(after, "onlineUser").Id, AuthRow(after, ElementPermissionCodes.OnlineUserView).ParentId);
        Assert.True(await IsBoundAsync(db.Context,
            AuthRow(after, ElementPermissionCodes.OnlineUserView).Id, AuthRow(after, ElementPermissionCodes.ApiOnlineUserView).Id));
        Assert.True(await IsBoundAsync(db.Context,
            AuthRow(after, ElementPermissionCodes.UserImpersonate).Id, AuthRow(after, ElementPermissionCodes.ApiUserImpersonate).Id));
    }

    [Fact]
    public async Task MenusTheAdministratorDeleted_AreNotRestored()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, catalog);
        db.Context.ChangeTracker.Clear();

        await HardDeleteAsync(db.Context, AuthSystem, "role", "operationLog");
        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.False(result.Changed);
        var all = await AllPermissionsAsync(db.Context);
        Assert.DoesNotContain(all, p => p.SystemId == AuthSystem && (p.Code == "role" || p.Code == "operationLog"));
        Assert.Equal(NodeCount(catalog) - 2, all.Count);
    }

    [Fact]
    public async Task WithoutTheUserMenu_OnlyTheImpersonateApiIsRestored_NotAnOrphanElement()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, catalog);
        db.Context.ChangeTracker.Clear();

        // 管理员删掉了 user 菜单（连同它下面的 Element），模拟登录的 Api 也不在库里（升级前的库）
        await HardDeleteAsync(db.Context, AuthSystem,
            "user", ElementPermissionCodes.UserAccountUpdate, ElementPermissionCodes.UserImpersonate, ElementPermissionCodes.ApiUserImpersonate);
        var logger = new RecordingLogger();

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog, logger);

        Assert.Equal(1, result.PermissionsAdded);
        Assert.Equal(0, result.RelationsAdded);
        var all = await AllPermissionsAsync(db.Context);
        Assert.Contains(all, p => p.Code == ElementPermissionCodes.ApiUserImpersonate);
        Assert.DoesNotContain(all, p => p.Code == ElementPermissionCodes.UserImpersonate);
        Assert.DoesNotContain(all, p => p.SystemId == AuthSystem && p.Code == "user");
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(ElementPermissionCodes.UserImpersonate));
    }

    [Fact]
    public async Task ElementExistsButItsBindingIsMissing_AddsOnlyTheBinding()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, catalog);
        db.Context.ChangeTracker.Clear();
        var rows = await AllPermissionsAsync(db.Context);
        var kickElement = AuthRow(rows, ElementPermissionCodes.OnlineUserKick);
        var kickApi = AuthRow(rows, ElementPermissionCodes.ApiOnlineUserKick);
        await db.Context.Set<PermissionRelation>().Where(r => r.LeadingPermissionId == kickElement.Id).ExecuteDeleteAsync();
        Assert.False(await IsBoundAsync(db.Context, kickElement.Id, kickApi.Id));

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(0, result.PermissionsAdded);
        Assert.Equal(1, result.RelationsAdded);
        Assert.True(await IsBoundAsync(db.Context, kickElement.Id, kickApi.Id));
        Assert.Equal(NodeCount(catalog), await db.Context.Set<Permission>().CountAsync());
    }

    [Fact]
    public async Task HalfFilledDatabase_OnlyAddsWhatIsMissing_AndAttachesToTheExistingRows()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, catalog);
        db.Context.ChangeTracker.Clear();
        // 半截状态：菜单和 Api 已在库里（例如手工补过），Element 和绑定缺失
        var before = await AllPermissionsAsync(db.Context);
        await HardDeleteAsync(db.Context, AuthSystem, ElementPermissionCodes.OnlineUserKick);

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(1, result.PermissionsAdded);
        Assert.Equal(1, result.RelationsAdded);
        var after = await AllPermissionsAsync(db.Context);
        var existingMenu = AuthRow(before, "onlineUser");
        var existingApi = AuthRow(before, ElementPermissionCodes.ApiOnlineUserKick);
        // 菜单和 Api 还是原来的那一行，没有被重建；新补的 Element 接在它们上面
        Assert.Equal(existingMenu.Id, AuthRow(after, "onlineUser").Id);
        Assert.Equal(existingApi.Id, AuthRow(after, ElementPermissionCodes.ApiOnlineUserKick).Id);
        var kickElement = AuthRow(after, ElementPermissionCodes.OnlineUserKick);
        Assert.Equal(existingMenu.Id, kickElement.ParentId);
        Assert.True(await IsBoundAsync(db.Context, kickElement.Id, existingApi.Id));
    }

    [Fact]
    public async Task LegacyDatabase_AddsEverythingTheKickAndImpersonateEndpointsNeed_AndNothingElse()
    {
        using var db = new SqliteAuthDb();
        var userMenu = await SeedLegacyAuthRowsAsync(db.Context);
        var logger = new RecordingLogger();

        var result = await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.Auth), logger);

        // 在线用户菜单 + 查看/踢人 Element + 查看/踢人 Api + 模拟登录 Element + 模拟登录 Api = 7；
        // Agent 模块（ensure 菜单 + 5 个写管控绑定 Element + 5 个 Api，读接口不单独设权限）= 11；
        // 合计 18 行新增权限、8 条 Element→Api 绑定（MCP 权限改由 McpResourceRegistrationService 注册，不在静态目录里）
        Assert.Equal(18, result.PermissionsAdded);
        Assert.Equal(8, result.RelationsAdded);
        var all = await AllPermissionsAsync(db.Context);
        Assert.Equal(2 + 18, all.Count);

        var menu = AuthRow(all, "onlineUser");
        Assert.Equal(PermissionTypes.Menu, menu.Type);
        var kickElement = AuthRow(all, ElementPermissionCodes.OnlineUserKick);
        Assert.Equal(PermissionTypes.Element, kickElement.Type);
        Assert.Equal(menu.Id, kickElement.ParentId);
        var kickApi = AuthRow(all, ElementPermissionCodes.ApiOnlineUserKick);
        Assert.Equal(PermissionTypes.Api, kickApi.Type);
        Assert.Equal(ServiceIdOf(MasaStackProject.Auth), kickApi.AppId);
        Assert.True(await IsBoundAsync(db.Context, kickElement.Id, kickApi.Id));
        var viewElement = AuthRow(all, ElementPermissionCodes.OnlineUserView);
        Assert.Equal(PermissionTypes.Element, viewElement.Type);
        Assert.Equal(menu.Id, viewElement.ParentId);
        var viewApi = AuthRow(all, ElementPermissionCodes.ApiOnlineUserView);
        Assert.Equal(PermissionTypes.Api, viewApi.Type);
        Assert.Equal(ServiceIdOf(MasaStackProject.Auth), viewApi.AppId);
        Assert.True(await IsBoundAsync(db.Context, viewElement.Id, viewApi.Id));

        var impersonateElement = AuthRow(all, ElementPermissionCodes.UserImpersonate);
        Assert.Equal(PermissionTypes.Element, impersonateElement.Type);
        Assert.Equal(userMenu.Id, impersonateElement.ParentId);
        var impersonateApi = AuthRow(all, ElementPermissionCodes.ApiUserImpersonate);
        Assert.True(await IsBoundAsync(db.Context, impersonateElement.Id, impersonateApi.Id));

        // MCP 工具权限不再由静态 PermissionCatalog 播种，而由 McpResourceRegistrationService 幂等注册
        // （McpResourceRegistrationServiceTests 单独验证其权限树与绑定结构）；静态播种本身不应夹带 mcp 分组
        Assert.DoesNotContain(all, p => p.Code == "mcp" && p.Type == PermissionTypes.Menu);

        // 只补代码依赖的行：首次播种的菜单（role、org……）管理员可能删过，不还原
        Assert.DoesNotContain(all, p => p.Code == "role");
        // team.add Element 依赖的 team 菜单不在库里：不造孤儿 Element，只告警
        Assert.DoesNotContain(all, p => p.Code == ElementPermissionCodes.TeamAdd);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(ElementPermissionCodes.TeamAdd));

        // 再来一次：什么都不该再加
        db.Context.ChangeTracker.Clear();
        Assert.False((await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.Auth))).Changed);
    }

    [Fact]
    public async Task LegacyDatabase_BuiltInAdminGetsTheKickApi_AndOrdinaryRoleGetsItThroughTheElement()
    {
        using var db = new SqliteAuthDb();
        await SeedLegacyAuthRowsAsync(db.Context);

        await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.Auth));

        var all = await AllPermissionsAsync(db.Context);
        var serviceId = ServiceIdOf(MasaStackProject.Auth);
        var path = $"/{OnlineUserService.BaseRoute}/{OnlineUserService.KickRoute}";
        var requestCode = $"{serviceId}." + Regex.Replace(Regex.Replace(path, @"\\", "."), "/", ".").Trim('.').ToLower();

        // 内置 admin 的权限 = 库里的全部权限，API 权限码 = 其中 Api 行的 ReplenishCode
        // （QueryUserPermissionDomainEvent / GetUserApiPermissionCodeQueryAsync 的口径）
        var adminCodes = all.Where(p => p.AppId == serviceId && p.Type == PermissionTypes.Api && p.Enabled)
            .Select(p => p.ReplenishCode).ToList();
        Assert.True(adminCodes.WildCardContains(requestCode));

        // 普通角色在授权树里只能勾选 Element，Api 经 Element 的绑定跟着拿到（PermissionRelation）
        var kickElement = AuthRow(all, ElementPermissionCodes.OnlineUserKick);
        var boundApiCodes = db.Context.Set<PermissionRelation>().AsNoTracking()
            .Where(r => r.LeadingPermissionId == kickElement.Id)
            .Select(r => r.AffiliationPermissionId).ToList()
            .Select(id => all.Single(p => p.Id == id).ReplenishCode).ToList();
        Assert.True(boundApiCodes.WildCardContains(requestCode));

        // 查看权限同理，且与踢人分开：admin 全量码里有，查看 Element 绑到查看 Api，踢人 Element 的绑定里没有它
        var viewRequestCode = MasaAuthorizeCode.Resolve(
            ElementPermissionCodes.ApiOnlineUserView, serviceId, $"/{OnlineUserService.BaseRoute}");
        Assert.True(adminCodes.WildCardContains(viewRequestCode));
        var viewElement = AuthRow(all, ElementPermissionCodes.OnlineUserView);
        var viewBoundApiCodes = db.Context.Set<PermissionRelation>().AsNoTracking()
            .Where(r => r.LeadingPermissionId == viewElement.Id)
            .Select(r => r.AffiliationPermissionId).ToList()
            .Select(id => all.Single(p => p.Id == id).ReplenishCode).ToList();
        Assert.True(viewBoundApiCodes.WildCardContains(viewRequestCode));
        Assert.False(boundApiCodes.WildCardContains(viewRequestCode));
    }

    // ---------- 系统之间互不影响 ----------

    [Fact]
    public async Task SystemsThatAreAlreadyThere_AreLeftAlone_AndMissingSystemsAreSeededOnTheirOwn()
    {
        using var db = new SqliteAuthDb();
        var catalog = Catalog();
        await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.Auth));
        var authIds = (await AllPermissionsAsync(db.Context)).Select(p => p.Id).ToHashSet();
        db.Context.ChangeTracker.Clear();

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(NodeCount(catalog) - authIds.Count, result.PermissionsAdded);
        Assert.Equal(0, result.RelationsAdded);
        var all = await AllPermissionsAsync(db.Context);
        Assert.Equal(NodeCount(catalog), all.Count);
        Assert.True(authIds.IsSubsetOf(all.Select(p => p.Id)));
    }

    [Fact]
    public async Task ASystemThatHasAnyRow_IsNotSeededAgain_EvenWhenNoneOfThoseRowsIsFromTheCatalog()
    {
        using var db = new SqliteAuthDb();
        // PM 里只有管理员自己建的一行：和过去"该系统下已有任何权限行就不播种"的闸门一致
        db.Context.Set<Permission>().Add(new Permission(
            MasaStackProject.PM.Name, WebIdOf(MasaStackProject.PM), "Custom", "custom", "custom", "", 1, PermissionTypes.Menu));
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();

        var result = await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.PM));

        Assert.False(result.Changed);
        Assert.Single(await AllPermissionsAsync(db.Context));
    }

    // ---------- 多实例同时启动 ----------

    [Fact]
    public async Task WhenAnotherInstanceWinsTheRace_TheSaveConflictIsRetriedOnce_AndNothingIsDuplicated()
    {
        var probe = new SaveChangesProbe();
        using var db = new SqliteAuthDb(probe);
        var catalog = Catalog();
        // 第一次保存之前，另一个实例已经把同一批行写进库里；第一次保存因此撞上唯一索引
        probe.FailNext = 1;
        probe.BeforeFailure = async () =>
        {
            using var other = db.CreateSiblingContext();
            await PermissionSeeder.EnsureAsync(other, catalog);
        };
        var logger = new RecordingLogger();

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog, logger);

        // 重试时按最新数据重新比对：行已经都在了，没有什么可加的
        Assert.False(result.Changed);
        Assert.Equal(1, probe.Saves);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(NodeCount(catalog), await db.Context.Set<Permission>().CountAsync());
        Assert.Equal(BindingCount(catalog), await db.Context.Set<PermissionRelation>().CountAsync());
    }

    [Fact]
    public async Task WhenTheFirstSaveFailsOnce_TheRetryWritesEverythingExactlyOnce()
    {
        var probe = new SaveChangesProbe { FailNext = 1 };
        using var db = new SqliteAuthDb(probe);
        var catalog = Catalog();

        var result = await PermissionSeeder.EnsureAsync(db.Context, catalog);

        Assert.Equal(NodeCount(catalog), result.PermissionsAdded);
        Assert.Equal(BindingCount(catalog), result.RelationsAdded);
        Assert.Equal(2, probe.Saves);
        Assert.Equal(NodeCount(catalog), await db.Context.Set<Permission>().CountAsync());
        Assert.Equal(BindingCount(catalog), await db.Context.Set<PermissionRelation>().CountAsync());
    }

    [Fact]
    public async Task WhenTheSaveKeepsFailing_ItIsRetriedOnlyOnce_ThenTheErrorSurfaces()
    {
        var probe = new SaveChangesProbe { FailNext = int.MaxValue };
        using var db = new SqliteAuthDb(probe);

        await Assert.ThrowsAsync<DbUpdateException>(() => PermissionSeeder.EnsureAsync(db.Context, Catalog()));

        Assert.Equal(2, probe.Saves);
        Assert.Equal(0, await db.Context.Set<Permission>().CountAsync());
    }

    [Fact]
    public async Task AppMenuList_SkipsEmptyUrlElementOnlyGroupingMenu_ButKeepsPageMenusAndMenuGroups()
    {
        using var db = new SqliteAuthDb();
        await PermissionSeeder.EnsureAsync(db.Context, OnlySystem(MasaStackProject.Auth));

        // 自建一个“无 Url、只挂 Element 的纯授权分组菜单”（与 MCP 注册服务建出的分组同构），不依赖静态 PermissionCatalog
        var groupMenu = new Permission(Guid.NewGuid(), MasaStackProject.Auth.Name, WebIdOf(MasaStackProject.Auth),
            "纯授权分组", "mcp", "", "", 99, PermissionTypes.Menu);
        var groupChild = new Permission(Guid.NewGuid(), MasaStackProject.Auth.Name, WebIdOf(MasaStackProject.Auth),
            "分组子项", "mcp.child", "", "", 1, PermissionTypes.Element);
        groupChild.SetParent(groupMenu.Id);
        db.Context.Set<Permission>().AddRange(groupMenu, groupChild);
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();

        var all = await AllPermissionsAsync(db.Context);
        var mcpMenu = AuthRow(all, "mcp");
        var userMenu = AuthRow(all, "user");
        var rolePermissionMenu = AuthRow(all, "RolePermission");
        var roleMenu = AuthRow(all, "role");

        // 模拟角色在授权树同时勾选了分组菜单及其子项
        var grantedIds = new List<Guid> { mcpMenu.Id, userMenu.Id, rolePermissionMenu.Id, roleMenu.Id };
        grantedIds.AddRange(all.Where(p => p.ParentId == mcpMenu.Id).Select(p => p.Id));

        var eventBus = StubProxy.Create<Masa.BuildingBlocks.Ddd.Domain.Events.IDomainEventBus>((method, args) =>
        {
            if (method.Name == "PublishAsync" && args is { Length: > 0 } && args[0] is QueryUserPermissionDomainEvent evt)
            {
                evt.Permissions = grantedIds;
                return (true, Task.CompletedTask);
            }
            return (false, null);
        });
        var userDomainService = new UserDomainService(
            null!, null!, NullLogger<UserDomainService>.Instance, null!, null!, null!, db.Context, null!, null!, null!);
        // DomainService.EventBus 是只读属性（DomainService 内部事件总线字段），测试直接写入其实例字段
        FieldInfo? eventBusField = null;
        for (var type = typeof(UserDomainService); type != null && eventBusField == null; type = type.BaseType)
        {
            eventBusField = type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .FirstOrDefault(f => typeof(IEventBus).IsAssignableFrom(f.FieldType));
        }
        Assert.NotNull(eventBusField);
        eventBusField!.SetValue(userDomainService, eventBus);

        // 缓存桩默认返回空集合，触发仓储回源分支（QueryHandler 在映射后还会按 AppId/Type/Enabled/userPermissionIds 再过滤一次）
        var permissionRepository = StubProxy.Create<IPermissionRepository>((method, _) =>
            method.Name == "GetListAsync" ? (true, Task.FromResult<IEnumerable<Permission>>(all)) : (false, null));
        var handler = new QueryHandler(
            null!, permissionRepository, db.Context, userDomainService,
            StubProxy.Create<IDistributedCacheClient>(), eventBus, NullLogger<QueryHandler>.Instance, null!, null!);

        var query = new AppMenuListQuery(WebIdOf(MasaStackProject.Auth), Guid.NewGuid());
        await handler.AppMenuListQueryAsync(query);

        Assert.DoesNotContain(query.Result, m => m.Code == "mcp");
        Assert.Contains(query.Result, m => m.Code == "user");
        var rolePermissionGroup = Assert.Single(query.Result, m => m.Code == "RolePermission");
        Assert.Contains(rolePermissionGroup.Children, m => m.Code == "role");
    }

    /// <summary>
    /// 记录保存次数；<see cref="FailNext"/> 次保存在真正写库之前抛 <see cref="DbUpdateException"/>，
    /// 模拟另一个实例抢先写入同一批行后撞上 (SystemId, AppId, Code) 的唯一索引。
    /// </summary>
    sealed class SaveChangesProbe : SaveChangesInterceptor
    {
        public int Saves { get; private set; }

        public int FailNext { get; set; }

        /// <summary>失败之前要做的事，用来模拟"另一个实例已经把行写进去了"。</summary>
        public Func<Task>? BeforeFailure { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves++;
            if (FailNext > 0)
            {
                FailNext--;
                if (BeforeFailure != null)
                {
                    await BeforeFailure();
                }

                throw new DbUpdateException("simulated unique index violation: another instance seeded the same rows");
            }

            return result;
        }
    }

    sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
