// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Infrastructure.Seeding;

/// <summary>一次播种实际写入的行数；两个数都是 0 表示库里已经是目录要求的样子。</summary>
internal readonly record struct PermissionSeedResult(int PermissionsAdded, int RelationsAdded)
{
    public bool Changed => PermissionsAdded > 0 || RelationsAdded > 0;
}

/// <summary>
/// 把库里的权限收敛到 <see cref="PermissionCatalog"/>。每次启动都调用，幂等；首次播种和存量库补齐是同一条路径：
/// <list type="bullet">
/// <item>按 <c>(SystemId, AppId, Code)</c> 认行；库里已有的行一律不改，管理员调整过的名称、顺序、图标都保留。</item>
/// <item>系统在库里还没有任何权限行：首次播种，目录里的行全部创建。</item>
/// <item>系统已经有权限行：只补 <see cref="PermissionSpec.Ensure"/> 的缺失行，其余的行管理员可能删过，不还原。</item>
/// <item>补出来的行缺父级（管理员删掉了父菜单）时跳过并告警，不造没有父级的孤儿；Ensure 的父级缺失则连父级一起补。</item>
/// <item>Element 到 Api 的绑定：两端都在、Element 是新建的或 Ensure 的、库里还没有这条绑定，才补。</item>
/// </list>
/// 整个目录只做两次批量预读（权限行、已有绑定）和一次 <c>SaveChanges</c>（原子）。多实例同时启动撞上唯一索引时，
/// 丢弃本次变更、按最新数据重来一次；再失败说明不是并发冲突，原样抛出。
/// 调用方要在它之后重建权限缓存（<c>SyncPermissionRedisCommand</c>），否则内置 admin 的"全部权限"缓存里没有新行。
/// </summary>
internal static class PermissionSeeder
{
    public static async Task<PermissionSeedResult> EnsureAsync(
        AuthDbContext context, IEnumerable<PermissionSystemSpec> systems, ILogger? logger = null)
    {
        var catalog = systems.ToList();
        try
        {
            return await ApplyAsync(context, catalog, logger);
        }
        catch (DbUpdateException ex)
        {
            logger?.LogWarning(ex, "Permission seeding hit a write conflict (another instance is probably seeding the same rows), re-checking once");
            context.ChangeTracker.Clear();
            return await ApplyAsync(context, catalog, logger);
        }
    }

    static async Task<PermissionSeedResult> ApplyAsync(
        AuthDbContext context, IReadOnlyList<PermissionSystemSpec> catalog, ILogger? logger)
    {
        var systemIds = catalog.Select(system => system.SystemId).Distinct().ToList();
        if (systemIds.Count == 0)
        {
            return default;
        }

        // 预读 1：目录涉及的系统在库里现有的全部权限行（不追踪：只用来认行和取 Id）
        var rows = await context.Set<Permission>()
            .AsNoTracking()
            .Where(permission => systemIds.Contains(permission.SystemId))
            .Select(permission => new { permission.Id, permission.SystemId, permission.AppId, permission.Code })
            .ToListAsync();

        var existing = new Dictionary<(string SystemId, string AppId, string Code), Guid>();
        foreach (var row in rows)
        {
            // 同一个 (SystemId, AppId, Code) 有重复行时（历史脏数据）取第一条，后面的父子、绑定都指向它
            existing.TryAdd((row.SystemId, row.AppId, row.Code), row.Id);
        }

        var systemsWithRows = rows.Select(row => row.SystemId).ToHashSet();
        var plans = catalog
            .Select(system => PlanPermissions(context, system, existing, systemsWithRows, logger))
            .ToList();

        await PlanBindingsAsync(context, plans);

        var result = new PermissionSeedResult(
            plans.Sum(plan => plan.Created.Count), plans.Sum(plan => plan.RelationsAdded));
        if (!result.Changed)
        {
            return result;
        }

        await context.SaveChangesAsync();

        foreach (var plan in plans.Where(plan => plan.Created.Count > 0 || plan.RelationsAdded > 0))
        {
            logger?.LogInformation(
                "Permission seed ({Mode}) for system {SystemId}: added {Permissions} permission row(s) and {Relations} element-to-api binding(s)",
                plan.FirstSeed ? "first seed" : "ensure", plan.Spec.SystemId, plan.Created.Count, plan.RelationsAdded);
        }

        return result;
    }

    /// <summary>
    /// 决定一个系统要创建哪些权限行并把它们加进上下文。父级总在子级之前（<see cref="PermissionSystemSpec.Walk"/>），
    /// 所以子级拿得到父级的 Id；新行的 Id 由 <see cref="PermissionSpec.ToPermission"/> 显式生成。
    /// </summary>
    static SystemPlan PlanPermissions(
        AuthDbContext context,
        PermissionSystemSpec system,
        Dictionary<(string SystemId, string AppId, string Code), Guid> existing,
        HashSet<string> systemsWithRows,
        ILogger? logger)
    {
        // 首次播种以"库里该系统还没有任何权限行"为准，在写入之前判定
        var plan = new SystemPlan(system, firstSeed: !systemsWithRows.Contains(system.SystemId));

        foreach (var (spec, parent) in system.Walk())
        {
            if (existing.TryGetValue((system.SystemId, spec.AppId, spec.Code), out var existingId))
            {
                plan.Resolved[spec] = existingId;
                continue;
            }

            if (!plan.FirstSeed && !spec.Ensure)
            {
                continue;
            }

            Guid? parentId = null;
            if (parent != null)
            {
                if (!plan.Resolved.TryGetValue(parent, out var resolvedParentId))
                {
                    logger?.LogWarning(
                        "Skipped {Permission} of system {SystemId}: its parent {Parent} does not exist (deleted by an administrator?), not creating an orphan",
                        spec, system.SystemId, parent);
                    continue;
                }

                parentId = resolvedParentId;
            }

            var permission = spec.ToPermission(system.SystemId);
            if (parentId.HasValue)
            {
                permission.SetParent(parentId.Value);
            }

            context.Set<Permission>().Add(permission);
            plan.Resolved[spec] = permission.Id;
            plan.Created.Add(spec);
        }

        return plan;
    }

    /// <summary>
    /// 补 Element 到 Api 的绑定。新建的 Element 没有旧绑定，只需要查"库里已有、要核对绑定"的 Element 现有的绑定（预读 2）。
    /// </summary>
    static async Task PlanBindingsAsync(AuthDbContext context, IReadOnlyList<SystemPlan> plans)
    {
        var existingElementIds = plans
            .SelectMany(plan => plan.Spec.Walk()
                .Where(node => plan.NeedsBindingCheck(node.Spec) && !plan.Created.Contains(node.Spec))
                .Select(node => plan.Resolved[node.Spec]))
            .Distinct()
            .ToList();

        var bound = new HashSet<(Guid ElementId, Guid ApiId)>();
        if (existingElementIds.Count > 0)
        {
            var pairs = await context.Set<PermissionRelation>()
                .AsNoTracking()
                .Where(relation => existingElementIds.Contains(relation.LeadingPermissionId))
                .Select(relation => new { relation.LeadingPermissionId, relation.AffiliationPermissionId })
                .ToListAsync();
            foreach (var pair in pairs)
            {
                bound.Add((pair.LeadingPermissionId, pair.AffiliationPermissionId));
            }
        }

        foreach (var plan in plans)
        {
            foreach (var (spec, _) in plan.Spec.Walk().Where(node => plan.NeedsBindingCheck(node.Spec)))
            {
                var elementId = plan.Resolved[spec];
                foreach (var api in spec.BindsApis)
                {
                    // Api 没解析出来（只有手写的、没有 Ensure 的 Api 才会）就不绑；HashSet.Add 同时挡掉同一对的重复声明
                    if (plan.Resolved.TryGetValue(api, out var apiId) && bound.Add((elementId, apiId)))
                    {
                        context.Set<PermissionRelation>().Add(new PermissionRelation(elementId, apiId));
                        plan.RelationsAdded++;
                    }
                }
            }
        }
    }

    /// <summary>一个系统这次播种的中间结果。</summary>
    sealed class SystemPlan(PermissionSystemSpec system, bool firstSeed)
    {
        public PermissionSystemSpec Spec { get; } = system;

        public bool FirstSeed { get; } = firstSeed;

        /// <summary>声明 → 库里已有或这次新建的行的 Id；没有这一行（也不会建）的声明不在里面。</summary>
        public Dictionary<PermissionSpec, Guid> Resolved { get; } = [];

        /// <summary>这次新建的声明。</summary>
        public HashSet<PermissionSpec> Created { get; } = [];

        public int RelationsAdded { get; set; }

        /// <summary>
        /// 要不要核对这个 Element 的绑定：行在，并且是这次新建的，或者是 Ensure 的。
        /// 管理员可能有意解绑过非 Ensure 的 Element 的 Api，不还原。
        /// </summary>
        public bool NeedsBindingCheck(PermissionSpec spec) =>
            spec.BindsApis.Count > 0 && Resolved.ContainsKey(spec) && (spec.Ensure || Created.Contains(spec));
    }
}
