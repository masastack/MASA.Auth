// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using StackExchange.Redis;

namespace Masa.Auth.Service.Admin.Domain.Agents.Services;

/// <summary>
/// Agent 令牌撤销。安全关键顺序：先成功写入 Redis（撤销水位线 + 目录状态），再提交 DB 状态变更，最后删持久授权行。
/// </summary>
public class AgentRevocationDomainService : DomainService
{
    readonly AuthDbContext _dbContext;
    readonly IAgentRepository _agentRepository;
    readonly IUnitOfWork _unitOfWork;
    readonly IConnectionMultiplexer _mux;
    readonly AgentCatalogSyncService _catalogSync;
    readonly ILogger<AgentRevocationDomainService> _logger;

    public AgentRevocationDomainService(
        AuthDbContext dbContext,
        IAgentRepository agentRepository,
        IUnitOfWork unitOfWork,
        IConnectionMultiplexer mux,
        AgentCatalogSyncService catalogSync,
        ILogger<AgentRevocationDomainService> logger)
    {
        _dbContext = dbContext;
        _agentRepository = agentRepository;
        _unitOfWork = unitOfWork;
        _mux = mux;
        _catalogSync = catalogSync;
        _logger = logger;
    }

    /// <summary>写 Agent 撤销水位线并删持久授权（refresh/reference/授权码行；Agent 保持启用时可重新换票）。</summary>
    public async Task<int> RevokeTokensAsync(Agent agent)
    {
        await WriteWatermarkAsync(agent);
        var removed = await RemovePersistedGrantsAsync(agent);
        _logger.LogInformation("Revoked agent {AgentId} tokens; watermark set and {Count} persisted grants removed", agent.Id, removed);
        return removed;
    }

    public async Task DisableAgentAsync(Agent agent)
    {
        // 先写 Redis 水位线 + 目录停用标记（失败直接抛出，DB 保持原状，绝不出现“以为停用其实旧 JWT 还能用”）
        await WriteWatermarkAsync(agent);
        await _catalogSync.MarkDisabledInRedisAsync(agent);

        agent.Disable();
        await _agentRepository.UpdateAsync(agent);
        await _unitOfWork.SaveChangesAsync();

        var removed = await RemovePersistedGrantsAsync(agent);
        _logger.LogInformation("Disabled agent {AgentId}; watermark set and {Count} persisted grants removed", agent.Id, removed);
    }

    async Task WriteWatermarkAsync(Agent agent) =>
        await _mux.GetDatabase().StringSetAsync(
            AgentAuthRedisKeys.RevokedAtKey(agent.Id),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            AgentAuthRedisKeys.RevokedAtTtl);

    async Task<int> RemovePersistedGrantsAsync(Agent agent)
    {
        if (string.IsNullOrEmpty(agent.ClientId)) return 0;
        var grants = _dbContext.Set<PersistedGrant>()
            .Where(g => g.ClientId == agent.ClientId
                        && g.Type != OnlineUserConsts.UserConsentType
                        && g.Type != OnlineUserConsts.PortalSessionType);
        return await grants.ExecuteDeleteAsync();
    }
}
