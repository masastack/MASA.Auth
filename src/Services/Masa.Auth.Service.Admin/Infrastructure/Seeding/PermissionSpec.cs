// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Infrastructure.Seeding;

/// <summary>
/// 一个内置权限的声明：展示属性、在所属应用（<see cref="AppId"/>）里的身份（<see cref="Code"/>）、父子关系、
/// Element 到 Api 的绑定，以及播种策略（<see cref="Ensure"/>）。
/// 只是数据，不碰数据库，由 <see cref="PermissionSeeder"/> 把库收敛到它；请用 <see cref="PermissionTreeBuilder"/> 创建，
/// 它保证"Menu/Element 属于 Web 应用、Api 属于服务应用"以及 <see cref="Ensure"/> 的约定。
/// 用类而不是 record：声明的身份是引用，不能因为字段恰好相同就被当成同一个。
/// </summary>
internal sealed class PermissionSpec
{
    public required PermissionTypes Type { get; init; }

    /// <summary>Menu/Element 是 Web 应用 Id，Api 是服务应用 Id。</summary>
    public required string AppId { get; init; }

    public required string Name { get; init; }

    public required string Code { get; init; }

    public string Url { get; init; } = "";

    public string Icon { get; init; } = "";

    public int Order { get; init; }

    /// <summary>
    /// 播种策略。<c>false</c>：只在所属系统首次播种（库里该系统还没有任何权限行）时创建，之后管理员可以改、可以删，不会被还原；
    /// <c>true</c>：代码依赖的行，每次启动缺了就补（接口权限、授予接口权限的 Element、随版本新增的页面菜单）。
    /// </summary>
    public bool Ensure { get; init; }

    /// <summary>子权限：Menu 下是 Element 或下级 Menu（二者不能并存）；Element 和 Api 没有子级。</summary>
    public IReadOnlyList<PermissionSpec> Children { get; init; } = [];

    /// <summary>授予这个 Element 时连带授予的 Api（对应 <c>PermissionRelation</c>）。</summary>
    public IReadOnlyList<PermissionSpec> BindsApis { get; init; } = [];

    /// <summary>
    /// 按声明创建一行新的权限。Id 显式生成：父子和绑定在保存之前就要用到它。父级由调用方 <c>SetParent</c>。
    /// </summary>
    public Permission ToPermission(string systemId) =>
        new(Guid.NewGuid(), systemId, AppId, Name, Code, Url, Icon, Order, Type);

    public override string ToString() => $"{Type} {AppId}/{Code}";
}

/// <summary>一个系统（<c>Permission.SystemId</c>）的权限目录；<see cref="Roots"/> 之下的所有声明都属于这个系统。</summary>
internal sealed record PermissionSystemSpec(string SystemId, IReadOnlyList<PermissionSpec> Roots)
{
    /// <summary>
    /// 先序遍历整份目录，父级总在子级之前，每个声明只返回一次。Element 之后紧跟它绑定的 Api（Api 没有父级，Parent 为 null）。
    /// </summary>
    public IEnumerable<(PermissionSpec Spec, PermissionSpec? Parent)> Walk()
    {
        var visited = new HashSet<PermissionSpec>();
        foreach (var root in Roots)
        {
            foreach (var node in Visit(root, null, visited))
            {
                yield return node;
            }
        }
    }

    static IEnumerable<(PermissionSpec Spec, PermissionSpec? Parent)> Visit(
        PermissionSpec spec, PermissionSpec? parent, HashSet<PermissionSpec> visited)
    {
        if (!visited.Add(spec))
        {
            yield break;
        }

        yield return (spec, parent);

        foreach (var child in spec.Children)
        {
            foreach (var node in Visit(child, spec, visited))
            {
                yield return node;
            }
        }

        foreach (var api in spec.BindsApis)
        {
            foreach (var node in Visit(api, null, visited))
            {
                yield return node;
            }
        }
    }
}

/// <summary>
/// 创建一个系统的权限目录。嵌套即父子（<c>children:</c>），<c>binds:</c> 即 Element 到 Api 的绑定，
/// 不再有 <c>Guid.NewGuid()</c> + <c>SetParent</c> + <c>BindApiPermission</c> 的手工接线。约定都集中在这里：
/// <list type="bullet">
/// <item>Menu / Element 属于 <c>webId</c>，Api 属于 <c>serviceId</c>。</item>
/// <item>Api 总是 <see cref="PermissionSpec.Ensure"/>：端点按请求路径推导权限码，库里没有对应的行，所有人（含内置 admin）都会 403。</item>
/// <item>绑定了 Api 的 Element 也总是 Ensure：授权树只渲染 Menu/Element，它是普通角色拿到这个 Api 的唯一入口。</item>
/// <item>Menu 默认只在首次播种时创建；随版本新增、存量库也要拿到的页面菜单显式写 <c>ensure: true</c>。</item>
/// </list>
/// <see cref="Build"/> 会拒绝写错的目录：没有挂到任何地方的声明、同一个 <c>(AppId, Code)</c> 声明两次、
/// 同一个父级下 Menu 与 Element 并存（与 <c>PermissionDomainService.CanAdd</c> 的规则一致）。
/// </summary>
internal sealed class PermissionTreeBuilder
{
    readonly string _systemId;
    readonly string _webId;
    readonly string? _serviceId;
    readonly List<PermissionSpec> _created = [];
    readonly HashSet<PermissionSpec> _hasParent = [];

    /// <param name="systemId">权限所属的系统（<c>Permission.SystemId</c>），即项目名。</param>
    /// <param name="webId">该系统 Web 应用的 Id，Menu / Element 属于它。</param>
    /// <param name="serviceId">该系统服务应用的 Id，Api 属于它；没有接口权限的系统（PM、DCC 等只有菜单）不用传，调用 <see cref="Api"/> 时会报错。</param>
    public PermissionTreeBuilder(string systemId, string webId, string? serviceId = null)
    {
        _systemId = systemId;
        _webId = webId;
        _serviceId = serviceId;
    }

    public PermissionSpec Menu(
        string name, string code, int order, string url = "", string icon = "",
        bool ensure = false, IReadOnlyList<PermissionSpec>? children = null)
    {
        children ??= [];
        foreach (var child in children)
        {
            if (child.Type == PermissionTypes.Api)
            {
                throw new InvalidOperationException($"{child} can not be a child of menu '{code}': bind it to an element instead");
            }

            if (!_hasParent.Add(child))
            {
                throw new InvalidOperationException($"{child} already has a parent, it can not be a child of menu '{code}' too");
            }
        }

        if (children.Select(child => child.Type).Distinct().Count() > 1)
        {
            throw new InvalidOperationException($"Menu '{code}' mixes menu and element children, which the permission page does not allow");
        }

        return Create(new PermissionSpec
        {
            Type = PermissionTypes.Menu,
            AppId = _webId,
            Name = name,
            Code = code,
            Url = url,
            Icon = icon,
            Order = order,
            Ensure = ensure,
            Children = children,
        });
    }

    public PermissionSpec Element(string name, string code, int order, PermissionSpec? binds = null, bool ensure = false)
    {
        if (binds is { Type: not PermissionTypes.Api })
        {
            throw new InvalidOperationException($"{binds} is not an Api permission: only Api permissions can be bound to element '{code}'");
        }

        return Create(new PermissionSpec
        {
            Type = PermissionTypes.Element,
            AppId = _webId,
            Name = name,
            Code = code,
            Order = order,
            Ensure = ensure || binds != null,
            BindsApis = binds == null ? Array.Empty<PermissionSpec>() : new[] { binds },
        });
    }

    public PermissionSpec Api(string name, string code, int order)
    {
        var serviceId = _serviceId
            ?? throw new InvalidOperationException($"System '{_systemId}' has no service id, its permissions can not contain the Api permission '{code}'");

        return Create(new PermissionSpec
        {
            Type = PermissionTypes.Api,
            AppId = serviceId,
            Name = name,
            Code = code,
            Order = order,
            Ensure = true,
        });
    }

    /// <summary>
    /// 汇总成系统目录。<paramref name="roots"/> 是最上层的声明（顶级 Menu，以及不被任何 Element 绑定的独立 Api）；
    /// 子级和被绑定的 Api 经 <c>children:</c>、<c>binds:</c> 自动带上。
    /// </summary>
    public PermissionSystemSpec Build(params PermissionSpec[] roots)
    {
        var system = new PermissionSystemSpec(_systemId, roots);
        var reachable = system.Walk().Select(node => node.Spec).ToHashSet();

        var orphans = _created.Where(spec => !reachable.Contains(spec)).ToList();
        if (orphans.Count > 0)
        {
            throw new InvalidOperationException(
                $"System '{_systemId}': {string.Join(", ", orphans)} would never be seeded: " +
                "list them as roots, or hang them under a menu (children:) / bind them to an element (binds:)");
        }

        var duplicated = reachable.GroupBy(spec => (spec.AppId, spec.Code)).FirstOrDefault(group => group.Count() > 1);
        if (duplicated != null)
        {
            throw new InvalidOperationException(
                $"System '{_systemId}': app '{duplicated.Key.AppId}' declares code '{duplicated.Key.Code}' more than once");
        }

        return system;
    }

    PermissionSpec Create(PermissionSpec spec)
    {
        _created.Add(spec);
        return spec;
    }
}
