// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class AgentRoleItemDto
{
    public Guid RoleId { get; set; }

    public string RoleCode { get; set; } = "";

    public string RoleName { get; set; } = "";
}
