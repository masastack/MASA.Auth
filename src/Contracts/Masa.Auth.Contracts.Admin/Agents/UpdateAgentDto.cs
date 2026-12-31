// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class UpdateAgentDto
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    public string Avatar { get; set; } = "";

    public Guid? OwnerTeamId { get; set; }
}
