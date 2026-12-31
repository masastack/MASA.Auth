// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpUserRoleDto
{
    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    public DateTime BindTime { get; set; }
}
