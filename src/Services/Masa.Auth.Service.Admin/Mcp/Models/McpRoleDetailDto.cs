// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp.Models;

/// <summary>
/// 角色详情故意不内嵌 Users（UserSelectDto 含未脱敏手机/邮箱），成员查询走 get_role_users。
/// </summary>
public class McpRoleDetailDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Code { get; set; } = "";

    public string Type { get; set; } = "";

    public string? Description { get; set; }

    public bool Enabled { get; set; }

    public int Limit { get; set; }

    public int AvailableQuantity { get; set; }

    public List<McpRolePermissionDto> Permissions { get; set; } = new();

    public List<Guid> ParentRoleIds { get; set; } = new();

    public List<Guid> ChildRoleIds { get; set; } = new();

    public List<Guid> TeamIds { get; set; } = new();

    public List<string> Clients { get; set; } = new();
}
