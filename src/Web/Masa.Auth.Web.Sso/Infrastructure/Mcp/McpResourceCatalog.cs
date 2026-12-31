// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Mcp;
using StackExchange.Redis;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// SSO 判断“哪些 scope / resource 属于 MCP 资源”的目录：直读共享 Redis Hash（Admin 写入），不回调 Admin。
/// 只把目录中启用（Enabled=true）资源下的 scope 视为 MCP scope（禁用资源的 scope 不再享受 CIMD 准入等 MCP 专属策略）。
/// </summary>
public interface IMcpResourceCatalog
{
    /// <summary>返回启用中的 MCP scope 名称集合（进程内缓存 10s；Redis 异常时沿用旧快照，无快照时返回空集并记 Warning）。</summary>
    Task<IReadOnlySet<string>> GetScopeNamesAsync(CancellationToken cancellationToken = default);
}

/// <summary><see cref="IMcpResourceCatalog"/> 的 Redis 实现（单例，跨请求共享快照；并发刷新用信号量合并）。</summary>
public sealed class McpResourceCatalog : IMcpResourceCatalog
{
    static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    sealed record Snapshot(HashSet<string> Scopes, DateTimeOffset ExpiresAt);

    readonly IConnectionMultiplexer _mux;
    readonly ILogger<McpResourceCatalog> _logger;
    readonly SemaphoreSlim _gate = new(1, 1);
    volatile Snapshot? _snapshot;

    public McpResourceCatalog(IConnectionMultiplexer mux, ILogger<McpResourceCatalog> logger)
    {
        _mux = mux ?? throw new ArgumentNullException(nameof(mux));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlySet<string>> GetScopeNamesAsync(CancellationToken cancellationToken = default)
    {
        var current = _snapshot;
        if (current != null && current.ExpiresAt > DateTimeOffset.UtcNow)
            return current.Scopes;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            current = _snapshot;
            if (current != null && current.ExpiresAt > DateTimeOffset.UtcNow)
                return current.Scopes;

            try
            {
                var entries = await _mux.GetDatabase().HashGetAllAsync(McpAuthProtocolConstants.CatalogHashKey)
                    .WaitAsync(McpAuthProtocolConstants.CatalogReadTimeout, cancellationToken);

                var scopes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    if (!entry.Value.HasValue) continue;
                    try
                    {
                        var item = McpResourceCatalogSerializer.Deserialize(entry.Value.ToString());
                        if (item is not { Enabled: true }) continue;
                        foreach (var scope in item.Scopes)
                        {
                            if (!string.IsNullOrWhiteSpace(scope)) scopes.Add(scope);
                        }
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogError(ex, "Corrupt MCP resource catalog entry field {Field} in Redis; skipping that entry", entry.Name.ToString());
                    }
                }

                var next = new Snapshot(scopes, DateTimeOffset.UtcNow.Add(CacheTtl));
                _snapshot = next;
                return next.Scopes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed reading MCP resource catalog from Redis; using last known snapshot if available");
                // 有旧快照用旧快照（MCP 目录变更不频繁）；无快照返回空集且不落 _snapshot，下次请求立即重试 Redis
                return current?.Scopes ?? new HashSet<string>(StringComparer.Ordinal);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
