// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using StackExchange.Redis;

namespace Masa.Auth.Web.Sso.Infrastructure.Agents;

public interface IAgentCatalogClient
{
    /// <summary>从共享 Redis Hash 读取 client_id 绑定的 Agent 目录项；未绑定 Agent 或值损坏返回 null（非异常），Redis 异常向外抛由调用方按场景决定策略。</summary>
    Task<AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default);
}

/// <summary>
/// 直接读共享 Redis（与 Admin 同实例同库），不走 HTTP 回调 Admin：
/// 无 401 鉴权问题、不依赖 Admin 进程存活，Admin 负责变更时即时写入与启动全量重建。
/// </summary>
public sealed class AgentCatalogClient : IAgentCatalogClient
{
    readonly IConnectionMultiplexer _mux;
    readonly ILogger<AgentCatalogClient> _logger;

    public AgentCatalogClient(IConnectionMultiplexer mux, ILogger<AgentCatalogClient> logger)
    {
        _mux = mux;
        _logger = logger;
    }

    public async Task<AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var value = await _mux.GetDatabase()
            .HashGetAsync(AgentAuthRedisKeys.CatalogHashKey, clientId)
            .WaitAsync(AgentAuthRedisKeys.CatalogReadTimeout, cancellationToken);
        if (!value.HasValue) return null;

        try
        {
            var entry = AgentCatalogSerializer.Deserialize(value.ToString());
            if (entry == null)
            {
                _logger.LogError("Agent catalog entry is null JSON for client {ClientId}; treating as unbound", clientId);
            }
            return entry;
        }
        catch (JsonException ex)
        {
            // 区分“键不存在（正常未绑定）”与“值损坏（契约/序列化漂移），后者按未绑定 fail-closed 并留 Error 日志
            _logger.LogError(ex, "Corrupt Agent catalog entry in Redis for client {ClientId}; treating as unbound", clientId);
            return null;
        }
    }
}
