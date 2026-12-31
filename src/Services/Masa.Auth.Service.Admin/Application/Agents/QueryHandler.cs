// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Application.Agents;

public class QueryHandler
{
    readonly AuthDbContext _dbContext;

    public QueryHandler(AuthDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [EventHandler]
    public async Task GetAgentDetailAsync(AgentDetailQuery query)
    {
        query.Result = await BuildDetailAsync(query.Id)
            ?? throw new UserFriendlyException($"Agent 不存在：{query.Id}");
    }

    [EventHandler]
    public async Task GetAgentPaginationAsync(AgentPaginationQuery query)
    {
        var input = query.Dto;
        var q = _dbContext.Set<Agent>().AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(input.Search))
        {
            var s = input.Search.Trim();
            q = q.Where(a => a.Code.Contains(s) || a.Name.Contains(s));
        }
        if (input.OwnerId is Guid ownerId) q = q.Where(a => a.OwnerId == ownerId);
        if (input.OwnerTeamId is Guid teamId) q = q.Where(a => a.OwnerTeamId == teamId);
        if (input.Enabled is bool enabled) q = q.Where(a => a.Enabled == enabled);

        var total = await q.CountAsync();
        var page = Math.Max(1, input.Page);
        var pageSize = input.PageSize <= 0 ? 20 : Math.Min(input.PageSize, 200);
        // 数据库侧投影子查询计数 RoleCount（避免未 Include 时内存导航集合为空导致恒 0）
        var rows = await q.OrderByDescending(a => a.CreationTime).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(a => new
            {
                a.Id,
                a.Code,
                a.Name,
                a.Enabled,
                a.OwnerId,
                a.OwnerTeamId,
                a.ClientId,
                RoleCount = a.Roles.Count(r => !r.IsDeleted)
            })
            .ToListAsync();

        var ownerIds = rows.Select(a => a.OwnerId).Distinct().ToList();
        var owners = ownerIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _dbContext.Set<User>().Where(u => ownerIds.Contains(u.Id))
                .Select(u => new { u.Id, Name = u.DisplayName ?? u.Account }).ToDictionaryAsync(x => x.Id, x => x.Name);

        query.Result = new PaginationDto<AgentListItemDto>(total, rows.Select(a => new AgentListItemDto
        {
            Id = a.Id,
            Code = a.Code,
            Name = a.Name,
            Enabled = a.Enabled,
            OwnerId = a.OwnerId,
            OwnerDisplayName = owners.TryGetValue(a.OwnerId, out var n) ? n : "",
            OwnerTeamId = a.OwnerTeamId,
            ClientId = a.ClientId ?? "",
            RoleCount = a.RoleCount
        }).ToList());
    }

    public async Task<AgentDetailDto?> BuildDetailAsync(Guid id)
    {
        var agent = await _dbContext.Set<Agent>().AsNoTracking()
            .Include(a => a.Roles).ThenInclude(r => r.Role)
            .FirstOrDefaultAsync(a => a.Id == id);
        if (agent == null) return null;

        var ownerName = await _dbContext.Set<User>().Where(u => u.Id == agent.OwnerId)
            .Select(u => u.DisplayName ?? u.Account).FirstOrDefaultAsync() ?? "";

        return new AgentDetailDto
        {
            Id = agent.Id,
            Code = agent.Code,
            Name = agent.Name,
            Description = agent.Description,
            Avatar = agent.Avatar,
            Enabled = agent.Enabled,
            OwnerId = agent.OwnerId,
            OwnerDisplayName = ownerName,
            OwnerTeamId = agent.OwnerTeamId,
            ClientId = agent.ClientId ?? "",
            Roles = agent.Roles.Select(r => new AgentRoleItemDto
            {
                RoleId = r.RoleId,
                RoleCode = r.Role?.Code ?? "",
                RoleName = r.Role?.Name ?? ""
            }).ToList(),
            CreationTime = agent.CreationTime
        };
    }
}
