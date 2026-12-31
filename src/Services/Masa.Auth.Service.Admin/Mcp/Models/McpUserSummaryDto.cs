// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpUserSummaryDto
{
    public Guid Id { get; set; }

    public string Account { get; set; } = "";

    public string? Name { get; set; }

    public string DisplayName { get; set; } = "";

    public bool Enabled { get; set; }

    public string? PhoneNumber { get; set; }

    public string? Email { get; set; }

    public DateTime CreationTime { get; set; }
}
