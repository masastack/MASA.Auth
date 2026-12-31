// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Mcp;

/// <summary>
/// 存于共享 Redis Hash（Admin 写、SSO 读，field = ApiResource.Name 即 resource URI）的 MCP 资源目录项值：
/// 只承载 SSO 判定所需的 scope 集合与启用状态。
/// </summary>
public class McpResourceCatalogEntry
{
    /// <summary>该资源下启用中的 OAuth scope 名称集合。</summary>
    public List<string> Scopes { get; set; } = new();

    /// <summary>资源是否启用（来自 <c>ApiResource.Enabled</c>）。</summary>
    public bool Enabled { get; set; }
}
