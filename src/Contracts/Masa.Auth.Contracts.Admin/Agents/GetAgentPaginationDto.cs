// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class GetAgentPaginationDto
{
    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 20;

    public string? Search { get; set; }

    public Guid? OwnerId { get; set; }

    public Guid? OwnerTeamId { get; set; }

    public bool? Enabled { get; set; }
}
