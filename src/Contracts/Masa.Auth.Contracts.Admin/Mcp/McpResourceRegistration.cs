// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Mcp;

/// <summary>
/// MCP 资源与工具 scope 的注册声明（供 Auth 进程内启动种子注册自身 MCP 资源）。
/// Auth 内部将协议部分投影为 <c>ApiResource</c>（带 mcp=true 标记）与 <c>ApiScope</c> 供 SSO 换票，
/// 同时投影为 RBAC 权限项供角色授权树勾选；重复提交幂等收敛，不删除多余已有行。
/// </summary>
public class McpResourceRegistration
{
    /// <summary>MCP 资源的 canonical URI（RFC 8707 resource / JWT aud），如 <c>https://xxx/mcp</c>，必填。</summary>
    public string Resource { get; set; } = "";

    /// <summary>资源显示名（<c>ApiResource.DisplayName</c>）。</summary>
    public string DisplayName { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>权限所属系统标识（<c>Permission.SystemId</c>，通常为项目名），必填。</summary>
    public string SystemId { get; set; } = "";

    /// <summary>RBAC Api 权限所属应用 Id（通常为业务服务 <c>serviceId</c>），资源服务器 RBAC 按此 appId 校验，必填。</summary>
    public string AppId { get; set; } = "";

    /// <summary>授权分组 Menu / Element 所属 Web 应用 Id；为空时回退为 <see cref="AppId"/>。</summary>
    public string? WebAppId { get; set; }

    /// <summary>纯授权分组节点的 Code（无导航 Url，不下发为左侧菜单），用于把同一系统的 MCP 工具权限聚组授权。</summary>
    public string PermissionGroupCode { get; set; } = "mcp";

    /// <summary>纯授权分组节点的显示名。</summary>
    public string PermissionGroupName { get; set; } = "MCP";

    /// <summary>本 MCP 资源声明的 scope 列表，至少 1 项。</summary>
    public List<McpScopeRegistration> Scopes { get; set; } = new();
}
