// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Service.Admin.Infrastructure.Seeding;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Masa.Contrib.StackSdks.Config;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 内置权限目录的不变量（不提交全量快照：行内容变了是正常的版本演进，需要被锁住的是"目录写得合不合规矩"）。
/// 规矩都是为了避免静默的 403：接口权限码在库里找不到对应的行，所有人（含内置 admin）调用都会被拒绝。
/// 后半部分是 <see cref="PermissionTreeBuilder"/> 对"写错的目录"的拒绝。
/// </summary>
public class PermissionCatalogTests
{
    const string WebId = "web-app";
    const string ServiceId = "service-app";

    static IReadOnlyList<PermissionSystemSpec> Catalog() =>
        PermissionCatalog.Build(project => $"{project.Name}-web-id", project => $"{project.Name}-service-id");

    static List<(string SystemId, PermissionSpec Spec, PermissionSpec? Parent)> Nodes() =>
        Catalog().SelectMany(system => system.Walk().Select(node => (system.SystemId, node.Spec, node.Parent))).ToList();

    static PermissionTreeBuilder NewBuilder() => new("sys", WebId, ServiceId);

    // ---------- 真实目录 ----------

    [Fact]
    public void Catalog_CoversTheSevenBuiltInSystems_InSeedOrder()
    {
        var expected = new[]
        {
            MasaStackProject.Auth.Name, MasaStackProject.PM.Name, MasaStackProject.DCC.Name, MasaStackProject.MC.Name,
            MasaStackProject.Scheduler.Name, MasaStackProject.TSC.Name, MasaStackProject.Alert.Name,
        };

        Assert.Equal(expected, Catalog().Select(system => system.SystemId));
    }

    [Fact]
    public void Codes_AreUnique_PerSystemAndApp()
    {
        var duplicated = Nodes()
            .GroupBy(node => (node.SystemId, node.Spec.AppId, node.Spec.Code))
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        // 库里 (SystemId, AppId, Code) 上有过滤唯一索引，目录里重复声明会让首次播种直接失败
        Assert.Empty(duplicated);
    }

    [Fact]
    public void MenusAndElements_BelongToTheWebApp_ApisToTheServiceApp_AndApisHaveNoParent()
    {
        // Catalog() 给每个项目的 Web / 服务应用 Id 加了项目名，所以能看出每一行取的是哪个应用的 Id
        foreach (var (systemId, spec, parent) in Nodes())
        {
            if (spec.Type == PermissionTypes.Api)
            {
                Assert.Equal($"{systemId}-service-id", spec.AppId);
                Assert.Null(parent);
            }
            else
            {
                Assert.Equal($"{systemId}-web-id", spec.AppId);
            }
        }
    }

    [Fact]
    public void EveryApi_AndEveryElementThatBindsAnApi_IsEnsured()
    {
        foreach (var (_, spec, _) in Nodes())
        {
            if (spec.Type == PermissionTypes.Api || spec.BindsApis.Count > 0)
            {
                // 否则存量库里缺了它，接口就会对所有人（含内置 admin）返回 403，或者普通角色没有授予入口
                Assert.True(spec.Ensure, $"{spec} must be ensured");
            }
        }
    }

    [Fact]
    public void KeyApiPermissions_AreDeclared_AndGrantedThroughAnElement()
    {
        var nodes = Nodes();
        var authSpecs = nodes.Where(node => node.SystemId == MasaStackProject.Auth.Name).Select(node => node.Spec).ToList();

        foreach (var apiCode in new[]
        {
            ElementPermissionCodes.ApiOnlineUserKick, ElementPermissionCodes.ApiOnlineUserView, ElementPermissionCodes.ApiUserImpersonate, ElementPermissionCodes.ApiTeamAdd,
            ElementPermissionCodes.ApiAgentCreate, ElementPermissionCodes.ApiAgentUpdate,
            ElementPermissionCodes.ApiAgentTransferOwner, ElementPermissionCodes.ApiAgentRole, ElementPermissionCodes.ApiAgentControl,
        })
        {
            var api = Assert.Single(authSpecs, spec => spec.Type == PermissionTypes.Api && spec.Code == apiCode);
            // 授权树只渲染 Menu/Element，普通角色经 Element 的绑定才拿得到这个 Api
            Assert.Contains(authSpecs, spec => spec.Type == PermissionTypes.Element && spec.BindsApis.Contains(api));
        }
    }

    [Fact]
    public void OnlyAuthDeclaresApiPermissions_SoTheOtherSystemsNeverAskForAServiceId()
    {
        var authName = MasaStackProject.Auth.Name;

        var catalog = PermissionCatalog.Build(
            project => $"{project.Name}-web-id",
            project => project.Name == authName
                ? "auth-service-id"
                : throw new InvalidOperationException($"{project.Name} has no api permissions, its service id must not be asked for"));

        Assert.All(catalog.Where(system => system.SystemId != authName),
            system => Assert.DoesNotContain(system.Walk(), node => node.Spec.Type == PermissionTypes.Api));
    }

    [Fact]
    public void Walk_ListsParentsBeforeTheirChildren_AndEveryDeclarationOnce()
    {
        foreach (var system in Catalog())
        {
            var order = system.Walk().Select(node => node.Spec).ToList();

            Assert.Equal(order.Count, order.Distinct().Count());
            foreach (var (spec, parent) in system.Walk())
            {
                if (parent != null)
                {
                    Assert.True(order.IndexOf(parent) < order.IndexOf(spec), $"{parent} must come before {spec}");
                }
            }
        }
    }

    // ---------- PermissionTreeBuilder：写错的目录被拒绝 ----------

    [Fact]
    public void Builder_PlacesMenusAndElementsInTheWebApp_AndApisInTheServiceApp()
    {
        var t = NewBuilder();
        var api = t.Api("A", "api.a", order: 1);
        var element = t.Element("E", "e", order: 1, binds: api);
        var menu = t.Menu("M", "m", order: 1, children: [element]);

        Assert.Equal(ServiceId, api.AppId);
        Assert.Equal(WebId, element.AppId);
        Assert.Equal(WebId, menu.AppId);
        Assert.Equal(PermissionTypes.Api, api.Type);
        Assert.Equal(PermissionTypes.Element, element.Type);
        Assert.Equal(PermissionTypes.Menu, menu.Type);
    }

    [Fact]
    public void Builder_EnsuresApisAndElementsThatBindAnApi_ButNotPlainMenusOrElements()
    {
        var t = NewBuilder();
        var api = t.Api("A", "api.a", order: 1);

        Assert.True(api.Ensure);
        Assert.True(t.Element("Bound", "bound", order: 1, binds: api).Ensure);
        Assert.False(t.Element("Plain", "plain", order: 2).Ensure);
        Assert.False(t.Menu("Menu", "menu", order: 1).Ensure);
        Assert.True(t.Menu("NewPage", "newPage", order: 2, ensure: true).Ensure);
    }

    [Fact]
    public void Builder_Api_WithoutAServiceId_Throws()
    {
        var t = new PermissionTreeBuilder("sys", WebId);

        Assert.Throws<InvalidOperationException>(() => t.Api("A", "api.a", order: 1));
    }

    [Fact]
    public void Builder_Menu_RejectsAnApiChild()
    {
        var t = NewBuilder();
        var api = t.Api("A", "api.a", order: 1);

        Assert.Throws<InvalidOperationException>(() => t.Menu("M", "m", order: 1, children: [api]));
    }

    [Fact]
    public void Builder_Menu_RejectsMixedMenuAndElementChildren()
    {
        var t = NewBuilder();
        var child = t.Menu("Child", "child", order: 1);
        var element = t.Element("E", "e", order: 1);

        Assert.Throws<InvalidOperationException>(() => t.Menu("Parent", "parent", order: 1, children: [child, element]));
    }

    [Fact]
    public void Builder_Menu_RejectsAChildThatAlreadyHasAParent()
    {
        var t = NewBuilder();
        var child = t.Element("E", "e", order: 1);
        t.Menu("First", "first", order: 1, children: [child]);

        Assert.Throws<InvalidOperationException>(() => t.Menu("Second", "second", order: 2, children: [child]));
    }

    [Fact]
    public void Builder_Element_CanOnlyBindApiPermissions()
    {
        var t = NewBuilder();
        var menu = t.Menu("M", "m", order: 1);

        Assert.Throws<InvalidOperationException>(() => t.Element("E", "e", order: 1, binds: menu));
    }

    [Fact]
    public void Builder_Build_RejectsDeclarationsThatNothingReaches()
    {
        var t = NewBuilder();
        var root = t.Menu("Root", "root", order: 1);
        t.Menu("Forgotten", "forgotten", order: 2);

        // 声明了却没挂到任何地方，播种时会被悄悄漏掉
        var error = Assert.Throws<InvalidOperationException>(() => t.Build(root));
        Assert.Contains("forgotten", error.Message);
    }

    [Fact]
    public void Builder_Build_RejectsTheSameCodeDeclaredTwiceInOneApp()
    {
        var t = NewBuilder();
        var first = t.Menu("First", "same", order: 1);
        var second = t.Menu("Second", "same", order: 2);

        var error = Assert.Throws<InvalidOperationException>(() => t.Build(first, second));
        Assert.Contains("same", error.Message);
    }

    [Fact]
    public void Builder_Build_AcceptsTheSameCodeInDifferentApps()
    {
        var t = NewBuilder();
        var element = t.Element("Same", "same", order: 1);
        var api = t.Api("Same", "same", order: 1);
        var menu = t.Menu("M", "m", order: 1, children: [element]);

        // (AppId, Code) 才是身份：Web 应用和服务应用里可以有同名的码
        var system = t.Build(menu, api);

        Assert.Equal(3, system.Walk().Count());
    }
}
