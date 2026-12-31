// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class AgentDetailDto
{
    public Guid Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    public string Avatar { get; set; } = "";

    public bool Enabled { get; set; }

    public Guid OwnerId { get; set; }

    public string OwnerDisplayName { get; set; } = "";

    public Guid? OwnerTeamId { get; set; }

    public string ClientId { get; set; } = "";

    public List<AgentRoleItemDto> Roles { get; set; } = new();

    public DateTime CreationTime { get; set; }
}
