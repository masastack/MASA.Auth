// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

/// <summary>
/// 共享 Redis Agent 目录 Hash 值的唯一序列化入口（Admin 写、SSO 读共用）。
/// 固定 PascalCase 与宽松属性名读取，避免两端各自依赖 JsonSerializer 默认行为，
/// 后续序列化口径调整只改这里，并配套契约测试。
/// </summary>
public static class AgentCatalogSerializer
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string Serialize(AgentCatalogEntry entry) => JsonSerializer.Serialize(entry, Options);

    /// <summary>反序列化失败时抛出 <see cref="JsonException"/>，由调用方区分“缺键”与“值损坏”。</summary>
    public static AgentCatalogEntry? Deserialize(string json) =>
        JsonSerializer.Deserialize<AgentCatalogEntry>(json, Options);
}
