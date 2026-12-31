// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Domain.Agents.Aggregates;

/// <summary>Agent 角色关联：复用现有 RBAC Role 授权（不含团队/直接权限，保持单一授权通道）。</summary>
public class AgentRole : FullEntity<Guid, Guid>
{
    public Guid AgentId { get; private set; }

    public Agent Agent { get; set; } = null!;

    public Guid RoleId { get; private set; }

    public Role Role { get; set; } = null!;

    private AgentRole()
    {
    }

    public AgentRole(Guid agentId, Guid roleId)
    {
        Id = Guid.NewGuid();
        AgentId = agentId;
        RoleId = roleId;
    }
}
