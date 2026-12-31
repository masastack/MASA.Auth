// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Mcp;

/// <summary>
/// Auth Admin 自有 <c>/mcp</c> 三个只读能力类别的 OAuth scope 名称（仅 Auth 私有使用，不代表其他业务服务的 scope，也不作为全局 Agent 默认 scope）。
/// 工具到 scope 的映射由各工具方法上的 <c>[McpToolScope]</c> 声明，<c>AllScopes</c> 由 SDK 的 <c>McpToolScopeCatalog</c> 自动汇总。
/// </summary>
internal static class AuthMcpScopes
{
    public const string UserRead = "mcp.auth.user.read";
    public const string RoleRead = "mcp.auth.role.read";
    public const string PermissionRead = "mcp.auth.permission.read";
}
