// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Mcp;
using StackExchange.Redis;

namespace Masa.Auth.Service.Admin.Mcp.Registration;

/// <summary>
/// 维护共享 Redis 中的 MCP 资源目录 Hash（<c>mcp:resource:catalog:v1</c>，field = resource canonical URI，value = <see cref="McpResourceCatalogEntry"/> JSON），
/// 供 SSO 直接读取判断“某 resource / scope 是否属于 MCP 资源”，无需 HTTP 回源 Admin、也不依赖可能丢 Properties 的 OIDC 资源缓存。
/// 数据事实源为 EF 中的 <c>ApiResource</c>（带 <c>Properties["mcp"]="true"</c>）。仅由 <see cref="McpResourceRegistrationService"/> 在目录相关数据变化时调用；
/// 只写有差异的 field、只删多余 field，不清空 Hash，也不重写未变化项，避免重建窗口 SSO 误判。
/// </summary>
public class McpResourceCatalogSyncService
{
    readonly AuthDbContext _dbContext;
    readonly IConnectionMultiplexer _mux;

    public McpResourceCatalogSyncService(AuthDbContext dbContext, IConnectionMultiplexer mux)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _mux = mux ?? throw new ArgumentNullException(nameof(mux));
    }

    /// <summary>按数据库当前 mcp=true 资源同步 Redis MCP 资源目录：只写新增/变化的 field，清理已不存在的 field，未变化项不重写。</summary>
    public async Task RebuildAllAsync(CancellationToken cancellationToken = default)
    {
        var resources = await _dbContext.Set<ApiResource>().AsNoTracking()
            .Include(r => r.ApiScopes)
            .Include(r => r.Properties)
            .ToListAsync(cancellationToken);

        var mcpResources = resources
            .Where(r => r.Properties.Any(p => p.Key == McpAuthProtocolConstants.ResourcePropertyKey
                                            && string.Equals(p.Value, "true", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var scopeIds = mcpResources
            .SelectMany(r => r.ApiScopes)
            .Select(rs => rs.ApiScopeId)
            .Distinct()
            .ToList();
        var scopeRows = await _dbContext.Set<ApiScope>().AsNoTracking()
            .Where(s => scopeIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.Enabled })
            .ToListAsync(cancellationToken);
        var scopeNameById = scopeRows.ToDictionary(s => s.Id, s => s.Name);
        var enabledScopeIds = scopeRows.Where(s => s.Enabled).Select(s => s.Id).ToHashSet();

        var desired = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in mcpResources)
        {
            var scopeNames = resource.ApiScopes
                .Select(rs => rs.ApiScopeId)
                .Where(enabledScopeIds.Contains)
                .Where(id => scopeNameById.ContainsKey(id))
                .Select(id => scopeNameById[id])
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            desired[resource.Name] = McpResourceCatalogSerializer.Serialize(new McpResourceCatalogEntry
            {
                Scopes = scopeNames,
                Enabled = resource.Enabled
            });
        }

        var db = _mux.GetDatabase();
        var existing = await db.HashGetAllAsync(McpAuthProtocolConstants.CatalogHashKey);
        var staleFields = existing
            .Select(e => e.Name.ToString())
            .Where(field => !desired.ContainsKey(field))
            .Select(field => new RedisValue(field))
            .ToArray();
        if (staleFields.Length > 0) await db.HashDeleteAsync(McpAuthProtocolConstants.CatalogHashKey, staleFields);

        var existingByField = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in existing)
        {
            existingByField[entry.Name.ToString()] = entry.Value.ToString();
        }
        var changedEntries = desired
            .Where(kv => !existingByField.TryGetValue(kv.Key, out var currentValue) || !string.Equals(currentValue, kv.Value, StringComparison.Ordinal))
            .Select(kv => new HashEntry(kv.Key, kv.Value))
            .ToArray();
        if (changedEntries.Length > 0) await db.HashSetAsync(McpAuthProtocolConstants.CatalogHashKey, changedEntries);
    }
}
