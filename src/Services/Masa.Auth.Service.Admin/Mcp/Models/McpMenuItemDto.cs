// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpMenuItemDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Code { get; set; } = "";

    public string Url { get; set; } = "";

    public string? Icon { get; set; }

    public List<McpMenuItemDto> Children { get; set; } = new();
}
