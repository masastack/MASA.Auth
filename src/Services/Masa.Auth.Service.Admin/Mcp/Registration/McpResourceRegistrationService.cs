// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Mcp;

namespace Masa.Auth.Service.Admin.Mcp.Registration;

/// <summary>
/// MCP 资源注册服务：把一份 <see cref="McpResourceRegistration"/> 声明幂等投影为 Auth 内部的：
/// ① OAuth 协议层 <c>ApiResource</c>（带 mcp=true 属性）+ <c>ApiScope</c> + 绑定（供 SSO 换票 / aud 收窄）；
/// ② RBAC 权限层 <c>Api</c> 权限（Code=scope 名）+ 无导航 Url 的纯授权分组 <c>Menu</c> 与 <c>Element</c>（供角色授权树勾选）+ <c>PermissionRelation</c> 绑定。
/// 只增/补齐、不删除多余行（管理员已建的非声明权限不被清掉）。完成后同步权限缓存；
/// 仅当影响 MCP 资源目录的数据（mcp 标记或 scope 绑定）实际变化时才刷新 Redis 目录。
/// OIDC 缓存由启动流程（<c>SyncCacheAsync</c>）负责刷新。
/// </summary>
public class McpResourceRegistrationService
{
    readonly AuthDbContext _dbContext;
    readonly IEventBus _eventBus;
    readonly McpResourceCatalogSyncService _catalogSync;

    public McpResourceRegistrationService(
        AuthDbContext dbContext,
        IEventBus eventBus,
        McpResourceCatalogSyncService catalogSync)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _catalogSync = catalogSync ?? throw new ArgumentNullException(nameof(catalogSync));
    }

    /// <summary>幂等注册一个 MCP 资源及其 scope/权限声明。参数非法抛 <see cref="UserFriendlyException"/>。</summary>
    public async Task<McpResourceRegistration> RegisterAsync(McpResourceRegistration input, CancellationToken cancellationToken = default)
    {
        var normalized = ValidateAndNormalize(input);

        try
        {
            return (await ApplyAsync(normalized, cancellationToken)).Registration;
        }
        catch (DbUpdateException)
        {
            // 多实例并发启动/自注册可能撞唯一索引：清追踪后按库里最新数据再收敛一次（与 PermissionSeeder 一致）
            _dbContext.ChangeTracker.Clear();
            return (await ApplyAsync(normalized, cancellationToken)).Registration;
        }
    }

    async Task<(McpResourceRegistration Registration, bool CatalogChanged)> ApplyAsync(McpResourceRegistration input, CancellationToken cancellationToken)
    {
        var catalogChanged = false;
        var scopes = input.Scopes;
        var scopeNames = scopes.Select(s => s.Name).ToList();
        var existingScopes = await _dbContext.Set<ApiScope>().Where(s => scopeNames.Contains(s.Name)).ToListAsync(cancellationToken);

        foreach (var item in scopes)
        {
            var displayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
            var existing = existingScopes.FirstOrDefault(s => s.Name == item.Name);
            if (existing == null)
            {
                var created = new ApiScope(item.Name, displayName, item.Description ?? "", false, false, true, true);
                _dbContext.Set<ApiScope>().Add(created);
                existingScopes.Add(created);
                catalogChanged = true;
            }
            else if (!string.IsNullOrWhiteSpace(item.DisplayName))
            {
                existing.Update(displayName, item.Description ?? "", existing.Required, existing.Emphasize, existing.ShowInDiscoveryDocument, existing.Enabled);
            }
        }

        var resource = await _dbContext.Set<ApiResource>()
            .Include(r => r.ApiScopes)
            .Include(r => r.Properties)
            .FirstOrDefaultAsync(r => r.Name == input.Resource, cancellationToken);
        if (resource == null)
        {
            resource = new ApiResource(input.Resource, string.IsNullOrWhiteSpace(input.DisplayName) ? input.Resource : input.DisplayName,
                input.Description ?? "", "", true, null, false, true);
            resource.BindProperties(new Dictionary<string, string> { [McpAuthProtocolConstants.ResourcePropertyKey] = "true" });
            _dbContext.Set<ApiResource>().Add(resource);
            catalogChanged = true;
        }
        else
        {
            if (!resource.Properties.Any(p => p.Key == McpAuthProtocolConstants.ResourcePropertyKey
                                            && string.Equals(p.Value, "true", StringComparison.OrdinalIgnoreCase)))
            {
                var props = resource.Properties.ToDictionary(p => p.Key, p => p.Value);
                props[McpAuthProtocolConstants.ResourcePropertyKey] = "true";
                resource.BindProperties(props);
                catalogChanged = true;
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        var scopeIdByName = existingScopes.Where(s => scopeNames.Contains(s.Name)).GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First().Id);
        var previousBoundScopeIds = resource.ApiScopes.Select(rs => rs.ApiScopeId).ToHashSet();
        var mergedScopeIds = resource.ApiScopes.Select(rs => rs.ApiScopeId)
            .Union(scopes.Select(s => scopeIdByName[s.Name]))
            .Distinct()
            .ToList();
        if (mergedScopeIds.Count != previousBoundScopeIds.Count || mergedScopeIds.Any(id => !previousBoundScopeIds.Contains(id)))
        {
            resource.BindApiScopes(mergedScopeIds);
            catalogChanged = true;
        }
        await _dbContext.SaveChangesAsync(cancellationToken);

        await EnsurePermissionsAsync(input, scopes, cancellationToken);

        await _eventBus.PublishAsync(new SyncPermissionRedisCommand());
        if (catalogChanged)
        {
            await _catalogSync.RebuildAllAsync(cancellationToken);
        }

        return (input, catalogChanged);
    }

    async Task EnsurePermissionsAsync(McpResourceRegistration input, List<McpScopeRegistration> scopes, CancellationToken cancellationToken)
    {
        var webAppId = string.IsNullOrWhiteSpace(input.WebAppId) ? input.AppId : input.WebAppId!;
        var groupCode = input.PermissionGroupCode;
        var appIds = new[] { input.AppId, webAppId }.Distinct(StringComparer.Ordinal).ToList();

        var existingPerms = await _dbContext.Set<Permission>()
            .Where(p => p.SystemId == input.SystemId && appIds.Contains(p.AppId))
            .ToListAsync(cancellationToken);

        var group = existingPerms.FirstOrDefault(p => p.AppId == webAppId && p.Code == groupCode && p.Type == PermissionTypes.Menu)
                    ?? existingPerms.FirstOrDefault(p => p.AppId == webAppId && p.Code == groupCode);
        if (group == null)
        {
            group = new Permission(Guid.NewGuid(), input.SystemId, webAppId, input.PermissionGroupName, groupCode, "", "", 100, PermissionTypes.Menu);
            _dbContext.Set<Permission>().Add(group);
        }

        var bindings = new List<(Guid ElementId, Guid ApiId)>();
        for (var i = 0; i < scopes.Count; i++)
        {
            var scope = scopes[i];
            var displayName = string.IsNullOrWhiteSpace(scope.DisplayName) ? scope.Name : scope.DisplayName;

            var api = existingPerms.FirstOrDefault(p => p.AppId == input.AppId && p.Code == scope.Name && p.Type == PermissionTypes.Api)
                      ?? existingPerms.FirstOrDefault(p => p.AppId == input.AppId && p.Code == scope.Name);
            if (api == null)
            {
                api = new Permission(Guid.NewGuid(), input.SystemId, input.AppId, displayName, scope.Name, "", "", i + 1, PermissionTypes.Api);
                _dbContext.Set<Permission>().Add(api);
            }

            var elementCode = scope.Name;
            var element = existingPerms.FirstOrDefault(p => p.AppId == webAppId && p.Code == elementCode);
            if (element == null)
            {
                element = new Permission(Guid.NewGuid(), input.SystemId, webAppId, displayName, elementCode, "", "", i + 1, PermissionTypes.Element);
                element.SetParent(group.Id);
                _dbContext.Set<Permission>().Add(element);
            }
            else if (element.GetParentId() == Guid.Empty)
            {
                element.SetParent(group.Id);
            }

            bindings.Add((element.Id, api.Id));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        var elementIds = bindings.Select(b => b.ElementId).Distinct().ToList();
        var existingRelations = await _dbContext.Set<PermissionRelation>()
            .Where(r => elementIds.Contains(r.LeadingPermissionId))
            .Select(r => new { r.LeadingPermissionId, r.AffiliationPermissionId })
            .ToListAsync(cancellationToken);
        var boundPairs = existingRelations.Select(r => (r.LeadingPermissionId, r.AffiliationPermissionId)).ToHashSet();

        foreach (var (elementId, apiId) in bindings)
        {
            if (boundPairs.Add((elementId, apiId)))
            {
                _dbContext.Set<PermissionRelation>().Add(new PermissionRelation(elementId, apiId));
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    static McpResourceRegistration ValidateAndNormalize(McpResourceRegistration input)
    {
        if (input == null) throw new ArgumentNullException(nameof(input));
        if (string.IsNullOrWhiteSpace(input.Resource))
            throw new UserFriendlyException("MCP 资源的 Resource（canonical URI）不能为空");
        if (string.IsNullOrWhiteSpace(input.SystemId))
            throw new UserFriendlyException("MCP 资源的 SystemId 不能为空");
        if (string.IsNullOrWhiteSpace(input.AppId))
            throw new UserFriendlyException("MCP 资源的 AppId 不能为空");
        if (input.Scopes == null || input.Scopes.Count == 0)
            throw new UserFriendlyException("MCP 资源至少需要一个 scope");

        var distinctScopes = new List<McpScopeRegistration>();
        foreach (var scope in input.Scopes)
        {
            if (scope == null || string.IsNullOrWhiteSpace(scope.Name) || scope.Name.Any(char.IsWhiteSpace))
                throw new UserFriendlyException("MCP scope 名称不能为空且不能包含空白字符");
            if (distinctScopes.All(s => !string.Equals(s.Name, scope.Name, StringComparison.Ordinal)))
                distinctScopes.Add(scope);
        }

        return new McpResourceRegistration
        {
            Resource = input.Resource.Trim(),
            DisplayName = input.DisplayName,
            Description = input.Description,
            SystemId = input.SystemId.Trim(),
            AppId = input.AppId.Trim(),
            WebAppId = input.WebAppId,
            PermissionGroupCode = string.IsNullOrWhiteSpace(input.PermissionGroupCode) ? "mcp" : input.PermissionGroupCode.Trim(),
            PermissionGroupName = string.IsNullOrWhiteSpace(input.PermissionGroupName) ? "MCP" : input.PermissionGroupName,
            Scopes = distinctScopes
        };
    }
}
