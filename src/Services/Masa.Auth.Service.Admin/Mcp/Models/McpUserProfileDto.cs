// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

/// <summary>
/// MCP 专用的用户概要。不包含 UserDetailDto 的 Password（密码哈希）、IdCard、Address、Landline，且 Account/PhoneNumber/Email 显式脱敏。
/// </summary>
public class McpUserProfileDto
{
    public Guid Id { get; set; }

    public string Account { get; set; } = "";

    public string? Name { get; set; }

    public string DisplayName { get; set; } = "";

    public bool Enabled { get; set; }

    public string? PhoneNumber { get; set; }

    public string? Email { get; set; }

    public string? CompanyName { get; set; }

    public string Department { get; set; } = "";

    public string Position { get; set; } = "";

    public Guid? StaffId { get; set; }

    public string? StaffDisplayName { get; set; }

    public Guid? CurrentTeamId { get; set; }

    public DateTime CreationTime { get; set; }

    public DateTime? ModificationTime { get; set; }
}
