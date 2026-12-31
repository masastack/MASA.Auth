// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Application.Agents;

public record CreateAgentCommand(CreateAgentDto Dto) : Command
{
    public CreateAgentResultDto Result { get; set; } = new();
}

public record UpdateAgentCommand(Guid Id, UpdateAgentDto Dto) : Command;

public record TransferAgentOwnerCommand(Guid Id, Guid NewOwnerId) : Command;

public record SetAgentEnabledCommand(Guid Id, bool Enable) : Command;

public record RevokeAgentTokensCommand(Guid Id) : Command
{
    public int RemovedGrantCount { get; set; }
}

public record RemoveAgentCommand(Guid Id) : Command;

public record UpdateAgentRolesCommand(Guid Id, List<Guid> RoleIds) : Command;

/// <summary>Owner 被停用/删除时自动回收其名下启用中的 Agent（禁用 + 水位线 + Client 禁用 + 目录停用）。</summary>
public record DisableAgentsOwnedByUserCommand(Guid OwnerId) : Command;
