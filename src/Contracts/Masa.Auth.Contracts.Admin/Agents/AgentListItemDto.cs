// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class AgentListItemDto
{
    public Guid Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public bool Enabled { get; set; }

    public Guid OwnerId { get; set; }

    public string OwnerDisplayName { get; set; } = "";

    public Guid? OwnerTeamId { get; set; }

    public string ClientId { get; set; } = "";

    public int RoleCount { get; set; }
}
