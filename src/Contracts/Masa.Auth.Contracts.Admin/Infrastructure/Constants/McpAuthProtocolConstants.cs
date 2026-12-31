// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

/// <summary>
/// MCP 资源目录的共享协议常量（Admin 写、SSO 读共用唯一定义）。
/// 仅包含协议与存储约定，不包含任何具体业务 MCP 的 scope 定义。
/// </summary>
public static class McpAuthProtocolConstants
{
    /// <summary>
    /// 共享 Redis 的 MCP 资源目录 Hash：field = ApiResource.Name（即 RFC 8707 resource / JWT aud），value = <c>McpResourceCatalogEntry</c> JSON。
    /// Admin 仅在 MCP 资源注册导致目录数据实际变化时写入，SSO 只读（不走 HTTP 回调）。
    /// </summary>
    public const string CatalogHashKey = "mcp:resource:catalog:v1";

    public static readonly TimeSpan CatalogReadTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>标记某个 <c>ApiResource</c> 属于 MCP 资源的 Properties 键（值固定为 <c>"true"</c>）。</summary>
    public const string ResourcePropertyKey = "mcp";
}
