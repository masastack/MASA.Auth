// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Mcp;

/// <summary>
/// 共享 Redis MCP 资源目录 Hash 值的唯一序列化入口（Admin 写、SSO 读共用），口径与 <c>AgentCatalogSerializer</c> 一致。
/// </summary>
public static class McpResourceCatalogSerializer
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string Serialize(McpResourceCatalogEntry entry) => JsonSerializer.Serialize(entry, Options);

    /// <summary>反序列化失败时抛出 <see cref="JsonException"/>，由调用方记录并按目录读取失败处理。</summary>
    public static McpResourceCatalogEntry? Deserialize(string json) =>
        JsonSerializer.Deserialize<McpResourceCatalogEntry>(json, Options);
}
