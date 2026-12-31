// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Service.Admin.Application.Sso.Commands;
using Masa.Auth.Service.Admin.Application.Sso.Queries;
using Masa.Auth.Service.Admin.Mcp;

namespace Masa.Auth.Service.Admin.Application.Agents;

public class CommandHandler
{
    readonly AuthDbContext _dbContext;
    readonly IAgentRepository _agentRepository;
    readonly IClientRepository _clientRepository;
    readonly AgentRevocationDomainService _revocationService;
    readonly AgentCatalogSyncService _catalogSync;
    readonly IUnitOfWork _unitOfWork;
    readonly IEventBus _eventBus;
    readonly ILogger<CommandHandler> _logger;

    public CommandHandler(
        AuthDbContext dbContext,
        IAgentRepository agentRepository,
        IClientRepository clientRepository,
        AgentRevocationDomainService revocationService,
        AgentCatalogSyncService catalogSync,
        IUnitOfWork unitOfWork,
        IEventBus eventBus,
        ILogger<CommandHandler> logger)
    {
        _dbContext = dbContext;
        _agentRepository = agentRepository;
        _clientRepository = clientRepository;
        _revocationService = revocationService;
        _catalogSync = catalogSync;
        _unitOfWork = unitOfWork;
        _eventBus = eventBus;
        _logger = logger;
    }

    [EventHandler(1)]
    public async Task CreateAgentAsync(CreateAgentCommand command)
    {
        var dto = command.Dto;
        var trimmedName = dto.Name?.Trim() ?? "";
        if (!Agent.IsValidCode(dto.Code))
            throw new UserFriendlyException($"Code 格式非法（仅小写字母、数字、中划线，首字符为字母或数字）：{dto.Code}");
        if (trimmedName.Length == 0 || trimmedName.Length > 50)
            throw new UserFriendlyException("Agent 名称不能为空且长度不能超过 50 个字符");
        if (dto.Code.Length > 0 && trimmedName.Length > 50)
            throw new UserFriendlyException("Agent 名称过长");

        if (await _dbContext.Set<Agent>().AnyAsync(a => a.Code == dto.Code))
            throw new UserFriendlyException($"Agent Code 已存在：{dto.Code}");

        await ValidateOwnerAsync(dto.OwnerId);
        await ValidateTeamAsync(dto.OwnerTeamId);

        string clientId;
        string? generatedSecret = null;
        Guid? createdClientEntityId = null;
        var normalizedDtoClientId = dto.ClientId?.Trim();
        if (!string.IsNullOrWhiteSpace(normalizedDtoClientId))
        {
            var clientEntity = await _clientRepository.FindAsync(c => c.ClientId == normalizedDtoClientId);
            if (clientEntity is null || clientEntity.ClientType != ClientTypes.Machine || !clientEntity.Enabled)
                throw new UserFriendlyException($"绑定的 Client 不存在、未启用或不是 Machine 类型：{normalizedDtoClientId}");
            if (await _dbContext.Set<Agent>().AnyAsync(a => a.ClientId == normalizedDtoClientId))
                throw new UserFriendlyException($"该 Client 已绑定其它 Agent：{normalizedDtoClientId}");
            clientId = clientEntity.ClientId;
        }
        else
        {
            clientId = $"agent-{dto.Code}";
            if (await _clientRepository.FindAsync(c => c.ClientId == clientId) is not null)
                throw new UserFriendlyException($"自动生成的 ClientId 已存在，请手工指定绑定 ClientId：{clientId}");

            generatedSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            createdClientEntityId = await CreateMachineClientAsync(clientId, trimmedName, generatedSecret);
        }

        Agent agent;
        try
        {
            agent = new Agent(dto.Code, trimmedName, dto.Description, dto.Avatar, dto.OwnerId, dto.OwnerTeamId, clientId);
            await _agentRepository.AddAsync(agent);
            await _unitOfWork.SaveChangesAsync();
        }
        catch
        {
            if (createdClientEntityId is Guid createdId)
            {
                await CompensateDeleteClientAsync(createdId);
            }
            throw;
        }

        await _catalogSync.UpsertAfterCommitAsync(agent);

        command.Result = new CreateAgentResultDto
        {
            Agent = await BuildDetailDtoAsync(agent.Id),
            GeneratedClientSecret = generatedSecret
        };
    }

    [EventHandler(2)]
    public async Task UpdateAgentAsync(UpdateAgentCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        await ValidateTeamAsync(command.Dto.OwnerTeamId);
        try
        {
            agent.Update(command.Dto.Name, command.Dto.Description, command.Dto.Avatar, command.Dto.OwnerTeamId);
        }
        catch (ArgumentException ex)
        {
            throw new UserFriendlyException(ex.Message);
        }
        await _agentRepository.UpdateAsync(agent);
        await _unitOfWork.SaveChangesAsync();
        await _catalogSync.UpsertAfterCommitAsync(agent);
    }

    [EventHandler(2)]
    public async Task TransferOwnerAsync(TransferAgentOwnerCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        await ValidateOwnerAsync(command.NewOwnerId);
        agent.TransferOwner(command.NewOwnerId);
        await _agentRepository.UpdateAsync(agent);
        await _unitOfWork.SaveChangesAsync();
    }

    [EventHandler(2)]
    public async Task SetEnabledAsync(SetAgentEnabledCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        if (command.Enable)
        {
            await ValidateOwnerAsync(agent.OwnerId);
            if (string.IsNullOrWhiteSpace(agent.ClientId)
                || await _clientRepository.FindAsync(c => c.ClientId == agent.ClientId) is null)
            {
                throw new UserFriendlyException("绑定的 Client 不存在，无法启用 Agent");
            }
            // 停用 Agent 时同步禁用了 Client，启用时须先把 Client 恢复启用（不再要求 Client 当前已启用）
            await SetClientEnabledAsync(agent.ClientId, true);
            agent.Enable();
            await _agentRepository.UpdateAsync(agent);
            await _unitOfWork.SaveChangesAsync();
            await _eventBus.PublishAsync(new SyncOidcCommand());
            await _catalogSync.UpsertAfterCommitAsync(agent);
        }
        else
        {
            // 先写 Redis 撤销水位线与目录停用，再停用 DB 和 Client
            await _revocationService.DisableAgentAsync(agent);
            await SetClientEnabledAsync(agent.ClientId, false);
            await _unitOfWork.SaveChangesAsync();
            await _eventBus.PublishAsync(new SyncOidcCommand());
        }
    }

    [EventHandler(2)]
    public async Task RevokeTokensAsync(RevokeAgentTokensCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        command.RemovedGrantCount = await _revocationService.RevokeTokensAsync(agent);
    }

    [EventHandler(2)]
    public async Task DisableAgentsOwnedByUserAsync(DisableAgentsOwnedByUserCommand command)
    {
        var agents = await _dbContext.Set<Agent>()
            .Where(a => a.OwnerId == command.OwnerId && a.Enabled)
            .ToListAsync();
        if (agents.Count == 0) return;

        var changed = false;
        foreach (var agent in agents)
        {
            try
            {
                // 复用停用链路：先写 Redis 水位线与目录停用，再停用 DB/Client（单个失败不影响其余 Agent）
                await _revocationService.DisableAgentAsync(agent);
                await SetClientEnabledAsync(agent.ClientId, false);
                changed = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to reclaim Agent {AgentId} after owner {OwnerId} was disabled or removed",
                    agent.Id, command.OwnerId);
            }
        }

        if (changed)
        {
            await _unitOfWork.SaveChangesAsync();
            await _eventBus.PublishAsync(new SyncOidcCommand());
        }
    }

    [EventHandler(2)]
    public async Task RemoveAgentAsync(RemoveAgentCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        await _revocationService.DisableAgentAsync(agent);
        await SetClientEnabledAsync(agent.ClientId, false);
        await _agentRepository.RemoveAsync(agent);
        await _unitOfWork.SaveChangesAsync();
        await _catalogSync.RemoveAfterCommitAsync(agent.ClientId);
        await _eventBus.PublishAsync(new SyncOidcCommand());
    }

    [EventHandler(2)]
    public async Task UpdateRolesAsync(UpdateAgentRolesCommand command)
    {
        var agent = await FindRequiredAgentAsync(command.Id);
        var roleIds = (command.RoleIds ?? new List<Guid>()).Where(id => id != Guid.Empty).Distinct().ToList();
        if (roleIds.Count > 0)
        {
            var enabledRoleCount = await _dbContext.Set<Role>().AsNoTracking().CountAsync(r => roleIds.Contains(r.Id) && r.Enabled);
            if (enabledRoleCount != roleIds.Count)
                throw new UserFriendlyException("角色列表包含不存在或未启用的角色");
        }

        // 差量更新：避免全删全插（软删 UPDATE + 重新 INSERT 同事务撞过滤唯一索引）
        var existing = await _dbContext.Set<AgentRole>().Where(r => r.AgentId == agent.Id).ToListAsync();
        var target = roleIds.ToHashSet();
        var toRemove = existing.Where(r => !target.Contains(r.RoleId)).ToList();
        if (toRemove.Count > 0) _dbContext.Set<AgentRole>().RemoveRange(toRemove);

        var existingRoleIds = existing.Select(r => r.RoleId).ToHashSet();
        foreach (var roleId in roleIds.Where(id => !existingRoleIds.Contains(id)))
        {
            _dbContext.Set<AgentRole>().Add(new AgentRole(agent.Id, roleId));
        }
        await _unitOfWork.SaveChangesAsync();
        await _catalogSync.UpsertAfterCommitAsync(agent);
    }

    #region Helpers

    async Task<Agent> FindRequiredAgentAsync(Guid id) =>
        await _dbContext.Set<Agent>().FirstOrDefaultAsync(a => a.Id == id)
        ?? throw new UserFriendlyException($"Agent 不存在：{id}");

    async Task ValidateOwnerAsync(Guid ownerId)
    {
        if (ownerId == Guid.Empty || !await _dbContext.Set<User>().AnyAsync(u => u.Id == ownerId && u.Enabled))
            throw new UserFriendlyException("负责人（OwnerId）不存在或未启用");
    }

    async Task ValidateTeamAsync(Guid? teamId)
    {
        if (teamId is null || teamId == Guid.Empty) return;
        if (!await _dbContext.Set<Team>().AnyAsync(t => t.Id == teamId))
            throw new UserFriendlyException("归属团队（OwnerTeamId）不存在");
    }

    async Task<Guid> CreateMachineClientAsync(string clientId, string name, string secret)
    {
        var grants = new List<string> { GrantType.CLIENT_CREDENTIALS, GrantType.TOKEN_EXCHANGE };
        // 不在 Client 记录里写死具体 MCP scope 清单（避免每加一个 MCP 都要改这里）：
        // 面向 MCP 资源换票时由 SSO 的 AgentMcpClientStore 对绑定 Agent 的 Client 动态放行启用中的 MCP scope。
        await _eventBus.PublishAsync(new AddClientCommand(new AddClientDto
        {
            ClientId = clientId,
            ClientName = name,
            Description = "Agent 身份绑定自动创建的 Machine 客户端",
            ClientType = ClientTypes.Machine,
            AllowedGrantTypes = grants,
            AllowedScopes = new List<string>(),
            RequirePkce = false,
            RequireClientSecret = true,
            AllowOfflineAccess = false
        }));

        var created = await _clientRepository.FindAsync(c => c.ClientId == clientId)
            ?? throw new UserFriendlyException("自动创建 Client 失败");
        var detail = await QueryClientDetailAsync(created.Id);
        detail.AccessTokenLifetime = AgentAuthRedisKeys.DefaultAgentAccessTokenLifetimeSeconds;
        detail.IncludeJwtId = true;
        detail.AccessTokenType = 0; // JWT
        detail.UpdateAccessTokenClaimsOnRefresh = false;
        detail.RequireClientSecret = true;
        detail.AllowOfflineAccess = false;
        detail.AllowedGrantTypes = grants;
        detail.AllowedScopes = new List<string>();
        detail.ClientSecrets.Add(new ClientSecretDto { Type = "SharedSecret", Value = secret, Description = "初始密钥" });
        await _eventBus.PublishAsync(new UpdateClientCommand(detail));
        await _eventBus.PublishAsync(new SyncOidcCommand());
        return created.Id;
    }

    async Task CompensateDeleteClientAsync(Guid clientEntityId)
    {
        try
        {
            var client = await _clientRepository.FindAsync(c => c.Id == clientEntityId);
            if (client != null)
            {
                await _clientRepository.RemoveAsync(client);
                await _unitOfWork.SaveChangesAsync();
            }
            await _eventBus.PublishAsync(new SyncOidcCommand());
        }
        catch (Exception cleanupEx)
        {
            _logger.LogError(cleanupEx, "Failed to compensate and remove orphan client {ClientEntityId} after Agent creation failure", clientEntityId);
        }
    }

    async Task<ClientDetailDto> QueryClientDetailAsync(Guid clientId)
    {
        var query = new ClientDetailQuery(clientId);
        await _eventBus.PublishAsync(query);
        return query.Result;
    }

    async Task SetClientEnabledAsync(string? clientId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        var client = await _clientRepository.FindAsync(c => c.ClientId == clientId);
        if (client == null || client.Enabled == enabled) return;
        var detail = await QueryClientDetailAsync(client.Id);
        detail.Enabled = enabled;
        await _eventBus.PublishAsync(new UpdateClientCommand(detail));
    }

    async Task<AgentDetailDto> BuildDetailDtoAsync(Guid id)
    {
        var query = new AgentDetailQuery(id);
        await _eventBus.PublishAsync(query);
        return query.Result;
    }

    #endregion
}
