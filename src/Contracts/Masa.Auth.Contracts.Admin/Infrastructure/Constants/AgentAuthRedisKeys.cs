// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Globalization;
using System.Text;

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

/// <summary>
/// Agent 令牌撤销水位线与 CIMD 缓存的 Redis 键协议（Admin 写、SSO/资源服务器读共用唯一定义）。
/// 水位线值统一存 unix 毫秒字符串（与 <see cref="KickWatermark"/> 一致）。
/// 不存 JWT 单 token 黑名单：MCP/Agent 令牌撤销依赖短 TTL + 本水位线（与 CIMD 文档缓存键不同，单 token 级即时失效走踢人/Agent 水位线）。
/// </summary>
public static class AgentAuthRedisKeys
{
    public const int MaxAgentAccessTokenLifetimeSeconds = 900;
    public const int DefaultAgentAccessTokenLifetimeSeconds = 300;

    /// <summary>Agent 撤销水位线 TTL：24 小时，远大于分钟级令牌寿命。</summary>
    public static readonly TimeSpan RevokedAtTtl = TimeSpan.FromHours(24);

    public static string RevokedAtKey(Guid agentId) => $"agent:revoked-at:{agentId}";

    /// <summary>Agent 目录 Hash：field = OAuth ClientId，value = AgentCatalogEntry JSON。Admin 写/启动全量同步，SSO 只读（不走 HTTP 回调）。</summary>
    public const string CatalogHashKey = "agent:catalog:by-client";

    public static readonly TimeSpan CatalogReadTimeout = TimeSpan.FromMilliseconds(300);

    public static string CimdDocCacheKey(string rawClientIdUrl) =>
        $"cimd:doc:v1:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawClientIdUrl))).ToLowerInvariant()}";

    /// <summary>判断 Agent 撤销水位线（unix 毫秒字符串）是否撤销了在指定时刻（iat 秒）签发的令牌。</summary>
    public static bool IsRevokedByWatermark(string? revokedAtMsRaw, long? issuedAtSeconds)
    {
        if (string.IsNullOrWhiteSpace(revokedAtMsRaw)) return false;
        if (!long.TryParse(revokedAtMsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var revokedAtMs))
            return false;
        return KickWatermark.IsKicked(revokedAtMs, issuedAtSeconds);
    }
}
