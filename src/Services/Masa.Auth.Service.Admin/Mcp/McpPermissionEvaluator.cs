// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;

namespace Masa.Auth.Service.Admin.Mcp;

/// <summary>基于 <see cref="AuthDbContext"/> 与 <see cref="IEventBus"/> 的 MCP 权限判定实现。</summary>
public sealed class McpPermissionEvaluator : IMcpPermissionEvaluator
{
    readonly AuthDbContext _dbContext;
    readonly IEventBus _eventBus;
    readonly ILogger<McpPermissionEvaluator> _logger;

    public McpPermissionEvaluator(AuthDbContext dbContext, IEventBus eventBus, ILogger<McpPermissionEvaluator> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<McpPermissionDecision> CheckAsync(
        string appId, string? sub, string? agentId, string requiredScope, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(requiredScope))
            return McpPermissionDecision.Deny("appId 或 scope 为空");

        try
        {
            var permissionIds = await _dbContext.Set<Permission>().AsNoTracking()
                .Where(p => p.AppId == appId
                            && p.Type == PermissionTypes.Api
                            && p.Code == requiredScope
                            && p.Enabled)
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            if (permissionIds.Count == 0)
            {
                _logger.LogWarning("No enabled RBAC permission found for MCP scope {Scope} on app {AppId}", requiredScope, appId);
                return McpPermissionDecision.Deny("未配置该工具 scope 对应的 RBAC 权限");
            }

            // 自主 Agent 令牌的 sub == agent_id；OBO 委派令牌虽带 agent_id，但 sub 是被委派用户 Id，走下方用户分支
            if (Guid.TryParse(sub, out var subjectId) && Guid.TryParse(agentId, out var agentIdValue) && subjectId == agentIdValue)
            {
                return await CheckAutonomousAgentAsync(agentIdValue, permissionIds, cancellationToken);
            }

            if (!Guid.TryParse(sub, out var userId))
                return McpPermissionDecision.Deny("访问令牌缺少有效用户 sub");

            var permissionQuery = new UserApiPermissionCodeQuery(appId, userId);
            await _eventBus.PublishAsync(permissionQuery);
            var expectedReplenishCode = $"{appId}.{requiredScope}";
            return permissionQuery.Result.Contains(expectedReplenishCode, StringComparer.Ordinal)
                ? McpPermissionDecision.Allow
                : McpPermissionDecision.Deny("当前用户没有该工具所需的 RBAC 权限");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MCP RBAC check failed for scope {Scope}; denying request (fail-closed)", requiredScope);
            return McpPermissionDecision.Deny("权限校验失败，请稍后重试");
        }
    }

    public async Task<IReadOnlyDictionary<Guid, List<string>>> GetAgentScopeCodesAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentIds);
        var result = agentIds.Distinct().ToDictionary(id => id, _ => new List<string>());
        if (result.Count == 0) return result;

        var ids = result.Keys.ToList();
        var agents = await _dbContext.Set<Agent>().AsNoTracking()
            .Include(a => a.Roles)
            .Where(a => ids.Contains(a.Id) && a.Enabled)
            .ToListAsync(cancellationToken);

        // 按角色集合分组，复用 PermissionsByRoleQuery 计算每组角色直接拥有的权限 Id（含角色层级与缓存逻辑，与 CheckAsync 口径一致）
        var distinctRoleSets = agents
            .Select(a => a.Roles.Select(r => r.RoleId).Distinct().OrderBy(x => x).ToList())
            .Where(r => r.Count > 0)
            .GroupBy(r => string.Join(',', r), StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        var permissionIdsByGroup = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var roleSet in distinctRoleSets)
        {
            var query = new PermissionsByRoleQuery(roleSet);
            await _eventBus.PublishAsync(query);
            permissionIdsByGroup[string.Join(',', roleSet)] = query.Result?.Distinct().ToList() ?? new List<Guid>();
        }

        var agentDirectIds = new Dictionary<Guid, List<Guid>>();
        foreach (var agent in agents)
        {
            var roleIds = agent.Roles.Select(r => r.RoleId).Distinct().OrderBy(x => x).ToList();
            if (roleIds.Count == 0) continue;
            var key = string.Join(',', roleIds);
            if (permissionIdsByGroup.TryGetValue(key, out var directIds))
                agentDirectIds[agent.Id] = directIds;
        }

        if (agentDirectIds.Count == 0) return result;

        var allDirectIds = agentDirectIds.Values.SelectMany(x => x).Distinct().ToList();
        var relations = await _dbContext.Set<PermissionRelation>().AsNoTracking()
            .Where(pr => allDirectIds.Contains(pr.LeadingPermissionId))
            .Select(pr => new { pr.LeadingPermissionId, pr.AffiliationPermissionId })
            .ToListAsync(cancellationToken);

        var directSetByAgent = agentDirectIds.ToDictionary(kv => kv.Key, kv => kv.Value.ToHashSet());
        var grantedIdsByAgent = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (agentId, directSet) in directSetByAgent)
        {
            var boundApiIds = relations
                .Where(r => directSet.Contains(r.LeadingPermissionId))
                .Select(r => r.AffiliationPermissionId);
            grantedIdsByAgent[agentId] = directSet.Union(boundApiIds).ToHashSet();
        }

        var allGrantedIds = grantedIdsByAgent.Values.SelectMany(x => x).Distinct().ToList();
        if (allGrantedIds.Count == 0) return result;

        var apiPermissions = await _dbContext.Set<Permission>().AsNoTracking()
            .Where(p => allGrantedIds.Contains(p.Id) && p.Type == PermissionTypes.Api && p.Enabled)
            .Select(p => new { p.Id, p.Code })
            .ToListAsync(cancellationToken);
        var codeById = apiPermissions.ToDictionary(p => p.Id, p => p.Code);

        foreach (var (agentId, grantedIds) in grantedIdsByAgent)
        {
            var codes = grantedIds
                .Where(codeById.ContainsKey)
                .Select(id => codeById[id])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            result[agentId] = codes;
        }

        return result;
    }

    async Task<McpPermissionDecision> CheckAutonomousAgentAsync(Guid agentId, List<Guid> permissionIds, CancellationToken cancellationToken)
    {
        var agent = await _dbContext.Set<Agent>().AsNoTracking()
            .Include(a => a.Roles)
            .FirstOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null || !agent.Enabled)
            return McpPermissionDecision.Deny("Agent 不存在或已停用");

        var roleIds = agent.Roles.Select(r => r.RoleId).Distinct().ToList();
        if (roleIds.Count == 0)
            return McpPermissionDecision.Deny("Agent 未授予任何角色");

        var rolePermissions = new PermissionsByRoleQuery(roleIds);
        await _eventBus.PublishAsync(rolePermissions);
        var rolePermissionIds = rolePermissions.Result;
        // PermissionsByRoleQuery 只汇总角色直接挂的权限 Id（不含 Element 绑定的 Api），这里补齐 PermissionRelation 展开
        var boundApiIds = await _dbContext.Set<PermissionRelation>().AsNoTracking()
            .Where(pr => rolePermissionIds.Contains(pr.LeadingPermissionId)
                         && permissionIds.Contains(pr.AffiliationPermissionId))
            .Select(pr => pr.AffiliationPermissionId)
            .ToListAsync(cancellationToken);
        var grantedIds = rolePermissionIds.Concat(boundApiIds).ToHashSet();
        return permissionIds.Any(grantedIds.Contains)
            ? McpPermissionDecision.Allow
            : McpPermissionDecision.Deny("Agent 的角色不包含该工具所需权限");
    }
}
