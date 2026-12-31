// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Service.Admin.Mcp;
using StackExchange.Redis;
using Role = Masa.Auth.Domain.Permissions.Aggregates.Role;

namespace Masa.Auth.Service.Admin.Domain.Agents.Services;

/// <summary>
/// 维护共享 Redis 中的 Agent 目录 Hash（field = ClientId，value = AgentCatalogEntry JSON），供 SSO 直接读取而无需 HTTP 回调 Admin。
/// 变更保存后即时增量写入；Admin 启动全量重建（只增删差异项，不清空 Hash，避免重建窗口 SSO 误判）。
/// <para>目录项包含 <c>GrantedScopes</c>（Agent 角色授予的权限 Code 集合）供 SSO OBO 换票源头裁剪 scope。
/// 角色/权限变更后的目录刷新失败时，删除受影响 Agent 的 Redis 目录 field（SSO 查不到目录即拒签 OBO，fail-closed），由后续刷新或 Admin 重启时的启动重建恢复。</para>
/// </summary>
public class AgentCatalogSyncService
{
    readonly AuthDbContext _dbContext;
    readonly IConnectionMultiplexer _mux;
    readonly ILogger<AgentCatalogSyncService> _logger;
    readonly IMcpPermissionEvaluator _permissionEvaluator;

    public AgentCatalogSyncService(
        AuthDbContext dbContext,
        IConnectionMultiplexer mux,
        ILogger<AgentCatalogSyncService> logger,
        IMcpPermissionEvaluator permissionEvaluator)
    {
        _dbContext = dbContext;
        _mux = mux;
        _logger = logger;
        _permissionEvaluator = permissionEvaluator;
    }

    static string SerializeEntry(Agent agent, List<string> grantedScopes) => AgentCatalogSerializer.Serialize(new AgentCatalogEntry
    {
        AgentId = agent.Id,
        AgentCode = agent.Code,
        AgentEnabled = agent.Enabled,
        GrantedScopes = grantedScopes
    });

    /// <summary>强一致写（失败抛出）：供停用/删除前“先写 Redis 再改 DB”的 fail-closed 路径使用。</summary>
    public async Task UpsertAsync(Agent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.ClientId)) return;
        var scopes = await _permissionEvaluator.GetAgentScopeCodesAsync(new[] { agent.Id });
        var granted = scopes.TryGetValue(agent.Id, out var list) ? list : new List<string>();
        await _mux.GetDatabase().HashSetAsync(AgentAuthRedisKeys.CatalogHashKey, agent.ClientId, SerializeEntry(agent, granted));
    }

    /// <summary>DB 已提交后的增量写：失败只记 Error 日志并删除该 Agent 目录 field（fail-closed 拒签 OBO），不向调用方抛错。</summary>
    public async Task UpsertAfterCommitAsync(Agent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.ClientId)) return;
        try
        {
            await UpsertAsync(agent);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Agent catalog sync failed after commit for Agent {AgentId} (ClientId {ClientId}); invalidating Redis entry until reconciliation",
                agent.Id, agent.ClientId);
            await RemoveFieldsFailClosedAsync(new[] { agent.ClientId });
        }
    }

    public async Task MarkDisabledInRedisAsync(Agent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.ClientId)) return;
        var wasEnabled = agent.Enabled;
        agent.Disable();
        try
        {
            await UpsertAsync(agent);
        }
        finally
        {
            if (wasEnabled) agent.Enable();
        }
    }

    /// <summary>DB 已删除后的增量移除：失败只记 Error 日志，由 Admin 重启时的启动重建清理残留 field。</summary>
    public async Task RemoveAfterCommitAsync(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        try
        {
            await _mux.GetDatabase().HashDeleteAsync(AgentAuthRedisKeys.CatalogHashKey, clientId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Agent catalog removal failed after commit for ClientId {ClientId}; Redis entry stale until reconciliation",
                clientId);
        }
    }

    /// <summary>
    /// 角色（或子角色层级）变更后刷新受影响 Agent 的 <c>GrantedScopes</c>；刷新异常时删除受影响 Agent 的目录 field（fail-closed 拒签 OBO）。
    /// 供 <c>[EventHandler(100)]</c> 在角色缓存（order 99）更新之后调用，保证读到最新角色权限。
    /// </summary>
    public async Task RefreshByRolesSafeAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken = default)
    {
        if (roleIds == null || roleIds.Count == 0) return;

        var affectedClientIds = new List<string>();
        try
        {
            var agentIds = await FindAgentIdsByRolesAsync(roleIds, cancellationToken);
            if (agentIds.Count == 0) return;

            var agents = await _dbContext.Set<Agent>().AsNoTracking()
                .Where(a => agentIds.Contains(a.Id) && a.ClientId != null && a.ClientId != "")
                .ToListAsync(cancellationToken);
            affectedClientIds = agents.Select(a => a.ClientId!).ToList();

            await UpsertManyAsync(agents, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent GrantedScopes refresh failed for roles; invalidating affected Redis catalog entries (fail-closed)");
            if (affectedClientIds.Count == 0)
            {
                affectedClientIds = await TryFindClientIdsByRolesAsync(roleIds);
            }
            await RemoveFieldsFailClosedAsync(affectedClientIds);
        }
    }

    /// <summary>权限项（Code/启停/Element-Api 绑定）变更后刷新受影响 Agent 的 <c>GrantedScopes</c>；失败进入角色的 fail-closed 清理。</summary>
    public async Task RefreshByPermissionsSafeAsync(IReadOnlyCollection<Guid> permissionIds, CancellationToken cancellationToken = default)
    {
        if (permissionIds == null || permissionIds.Count == 0) return;
        var affectedPermissionIds = permissionIds.ToList();
        try
        {
            var relatedRelations = await _dbContext.Set<PermissionRelation>().AsNoTracking()
                .Where(r => affectedPermissionIds.Contains(r.LeadingPermissionId) || affectedPermissionIds.Contains(r.AffiliationPermissionId))
                .Select(r => new { r.LeadingPermissionId, r.AffiliationPermissionId })
                .ToListAsync(cancellationToken);
            affectedPermissionIds = affectedPermissionIds
                .Union(relatedRelations.Select(r => r.LeadingPermissionId))
                .Union(relatedRelations.Select(r => r.AffiliationPermissionId))
                .ToList();

            var roleIds = await _dbContext.Set<Role>()
                .Where(r => r.Permissions.Any(rp => affectedPermissionIds.Contains(rp.PermissionId)))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);

            await RefreshByRolesSafeAsync(roleIds, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent GrantedScopes refresh by permissions failed; invalidating directly bound role Agents (fail-closed)");
            // 若连权限关系展开都失败，退化为只按入参 permissionIds 反查直接持有它的角色做 fail-closed 清理
            var fallbackRoleIds = await TryFindRoleIdsByPermissionsAsync(permissionIds);
            await RefreshByRolesSafeAsync(fallbackRoleIds, cancellationToken);
        }
    }

    public async Task RebuildAllAsync()
    {
        var agents = await _dbContext.Set<Agent>().AsNoTracking()
            .Where(a => a.ClientId != null && a.ClientId != "")
            .ToListAsync();

        await UpsertManyAsync(agents, CancellationToken.None);
        var desiredClientIds = agents.Select(a => a.ClientId!).ToHashSet(StringComparer.Ordinal);

        var db = _mux.GetDatabase();
        var existing = await db.HashGetAllAsync(AgentAuthRedisKeys.CatalogHashKey);
        var staleFields = existing
            .Select(e => e.Name.ToString())
            .Where(field => !desiredClientIds.Contains(field))
            .Select(field => new RedisValue(field))
            .ToArray();
        if (staleFields.Length > 0) await db.HashDeleteAsync(AgentAuthRedisKeys.CatalogHashKey, staleFields);
    }

    async Task UpsertManyAsync(List<Agent> agents, CancellationToken cancellationToken)
    {
        if (agents.Count == 0) return;
        var scopesByAgent = await _permissionEvaluator.GetAgentScopeCodesAsync(agents.Select(a => a.Id).ToList(), cancellationToken);
        var entries = agents
            .Select(a => new HashEntry(a.ClientId!,
                SerializeEntry(a, scopesByAgent.TryGetValue(a.Id, out var scopes) ? scopes : new List<string>())))
            .ToArray();
        await _mux.GetDatabase().HashSetAsync(AgentAuthRedisKeys.CatalogHashKey, entries);
    }

    async Task<List<Guid>> FindAgentIdsByRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken)
    {
        var allRelatedRoleIds = await ExpandAncestorRoleIdsAsync(roleIds.ToHashSet(), cancellationToken);
        return await _dbContext.Set<AgentRole>().AsNoTracking()
            .Where(ar => allRelatedRoleIds.Contains(ar.RoleId))
            .Select(ar => ar.AgentId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    async Task<List<Guid>> ExpandAncestorRoleIdsAsync(HashSet<Guid> initialRoleIds, CancellationToken cancellationToken)
    {
        var result = initialRoleIds.ToHashSet();
        var frontier = initialRoleIds.ToList();
        // PermissionsByRoleQuery 向下展开 ChildrenRoles（父角色权限含子角色），因此子角色权限变化时其父角色链上的 Agent 也受影响
        while (frontier.Count > 0)
        {
            var parents = await _dbContext.Set<RoleRelation>()
                .AsNoTracking()
                .Where(rr => frontier.Contains(rr.RoleId))
                .Select(rr => rr.ParentId)
                .Distinct()
                .ToListAsync(cancellationToken);
            var next = parents.Where(id => result.Add(id)).ToList();
            frontier = next;
        }
        return result.ToList();
    }

    async Task<List<string>> TryFindClientIdsByRolesAsync(IReadOnlyCollection<Guid> roleIds)
    {
        try
        {
            var agentIds = await FindAgentIdsByRolesAsync(roleIds, CancellationToken.None);
            return await _dbContext.Set<Agent>().AsNoTracking()
                .Where(a => agentIds.Contains(a.Id) && a.ClientId != null && a.ClientId != "")
                .Select(a => a.ClientId!)
                .ToListAsync();
        }
        catch (Exception lookupEx)
        {
            _logger.LogError(lookupEx, "Failed to resolve affected Agent ClientIds for fail-closed cleanup");
            return new List<string>();
        }
    }

    async Task<List<Guid>> TryFindRoleIdsByPermissionsAsync(IReadOnlyCollection<Guid> permissionIds)
    {
        try
        {
            return await _dbContext.Set<Role>()
                .Where(r => r.Permissions.Any(rp => permissionIds.Contains(rp.PermissionId)))
                .Select(r => r.Id)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve affected RoleIds for fail-closed cleanup");
            return new List<Guid>();
        }
    }

    async Task RemoveFieldsFailClosedAsync(IEnumerable<string> clientIds)
    {
        var fields = clientIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Select(id => new RedisValue(id)).ToArray();
        if (fields.Length == 0) return;
        try
        {
            await _mux.GetDatabase().HashDeleteAsync(AgentAuthRedisKeys.CatalogHashKey, fields);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove Agent catalog fields during fail-closed cleanup");
        }
    }
}
