// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class CreateAgentDto
{
    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    public string Avatar { get; set; } = "";

    public Guid OwnerId { get; set; }

    public Guid? OwnerTeamId { get; set; }

    /// <summary>已有 Machine 类型 ClientId；为空时自动按 agent-{Code} 创建绑定 Client。</summary>
    public string? ClientId { get; set; }
}
