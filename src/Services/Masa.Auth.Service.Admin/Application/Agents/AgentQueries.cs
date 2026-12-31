// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Application.Agents;

public record AgentPaginationQuery(GetAgentPaginationDto Dto) : Query<PaginationDto<AgentListItemDto>>
{
    public override PaginationDto<AgentListItemDto> Result { get; set; } = new();
}

public record AgentDetailQuery(Guid Id) : Query<AgentDetailDto>
{
    public override AgentDetailDto Result { get; set; } = new();
}
