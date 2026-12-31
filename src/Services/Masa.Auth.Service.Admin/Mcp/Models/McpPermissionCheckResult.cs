// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

public class McpPermissionCheckResult
{
    public Guid UserId { get; set; }

    public string AppId { get; set; } = "";

    public string Code { get; set; } = "";

    public bool Authorized { get; set; }

    public string? Message { get; set; }
}
