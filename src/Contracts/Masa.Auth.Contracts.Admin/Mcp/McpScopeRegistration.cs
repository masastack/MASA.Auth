// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Mcp;

/// <summary>
/// 单个 MCP 工具 scope 的注册声明：同时作为 OAuth <c>ApiScope.Name</c>、RBAC <c>Api</c> 权限的 <c>Code</c>
/// 与授权树勾选入口 <c>Element</c> 的 <c>Code</c>（Element 与 Api 分属 WebAppId/AppId，Code 同名便于核对与维护）。
/// </summary>
public class McpScopeRegistration
{
    /// <summary>scope 名称（OAuth <c>ApiScope.Name</c> 与 RBAC <c>Api</c> 权限 Code）。</summary>
    public string Name { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string Description { get; set; } = "";
}
