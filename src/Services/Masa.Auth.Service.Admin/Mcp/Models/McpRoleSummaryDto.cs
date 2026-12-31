// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpRoleSummaryDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Code { get; set; } = "";

    public string Type { get; set; } = "";

    public string? Description { get; set; }

    public bool Enabled { get; set; }

    public int Limit { get; set; }
}
