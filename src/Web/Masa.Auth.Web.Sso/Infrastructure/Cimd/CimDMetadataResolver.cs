// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Stores;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using StackExchange.Redis;

namespace Masa.Auth.Web.Sso.Infrastructure.Cimd;

public sealed record CimDResolveResult(bool Success, CimDCacheEntry? Entry, bool IsTransient, string? Error)
{
    public static CimDResolveResult Ok(CimDCacheEntry entry) => new(true, entry, false, null);

    public static CimDResolveResult Fail(bool transient, string? error) => new(false, null, transient, error);
}

/// <summary>
/// CIMD 元数据解析器（含 Redis 正缓存、外链 jwks_uri 拉取、URL 与 SSRF 防护）。
/// 严格不缓存任何错误或非法文档（无负缓存）。
/// </summary>
public sealed class CimDMetadataResolver
{
    // 本地缓存上下限常量（CIMD -03 未规定秒数，AS 本地策略 SHOULD 设上下限）
    const int CacheMinTtlSeconds = 300;
    const int CacheMaxTtlSeconds = 600;

    readonly CimDMetadataFetcher _fetcher;
    readonly IConnectionMultiplexer _mux;
    readonly IResourceStore _resourceStore;
    readonly ICimDOutboundRateLimiter _rateLimiter;
    readonly ILogger<CimDMetadataResolver> _logger;
    readonly IMcpResourceCatalog _mcpCatalog;

    public CimDMetadataResolver(
        CimDMetadataFetcher fetcher,
        IConnectionMultiplexer mux,
        IResourceStore resourceStore,
        ICimDOutboundRateLimiter rateLimiter,
        ILogger<CimDMetadataResolver> logger,
        IMcpResourceCatalog mcpCatalog)
    {
        _fetcher = fetcher;
        _mux = mux;
        _resourceStore = resourceStore;
        _rateLimiter = rateLimiter;
        _logger = logger;
        _mcpCatalog = mcpCatalog ?? throw new ArgumentNullException(nameof(mcpCatalog));
    }

    public async Task<CimDResolveResult> ResolveAsync(string clientIdUrl, CancellationToken cancellationToken = default)
    {
        var urlError = ClientIdUrlValidator.Validate(clientIdUrl);
        if (urlError != null) return CimDResolveResult.Fail(false, urlError);

        var cacheKey = AgentAuthRedisKeys.CimdDocCacheKey(clientIdUrl);

        // 1. 只读正缓存（绝不缓存或读取负缓存）
        try
        {
            var cached = await _mux.GetDatabase().StringGetAsync(cacheKey);
            if (cached.HasValue)
            {
                var entry = JsonSerializer.Deserialize<CimDCacheEntry>(cached.ToString());
                if (entry != null && string.Equals(entry.ClientIdUrl, clientIdUrl, StringComparison.Ordinal))
                    return CimDResolveResult.Ok(entry);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed reading CIMD positive cache from Redis; falling back to origin fetch");
        }

        // 2. 出站限流检查（仅未命中正缓存、真正需要出站抓取时消耗配额；超限按瞬时失败返回且不写缓存）
        if (!_rateLimiter.TryAcquire(clientIdUrl))
        {
            _logger.LogWarning("CIMD outbound fetch rate limit exceeded for host {Host}", new Uri(clientIdUrl).Host);
            return CimDResolveResult.Fail(true, "CIMD outbound rate limit exceeded for target host.");
        }

        // 3. 抓取 CIMD 文档（禁重定向 0 跳、SSRF、5KB、5s）
        var fetch = await _fetcher.FetchJsonAsync(clientIdUrl, cancellationToken);
        if (!fetch.Succeeded)
            return CimDResolveResult.Fail(fetch.IsTransient, fetch.Error);

        // 3. CIMD OAuth scope 上界：仅限 MCP 资源目录中启用资源下的启用 ApiScope 与最小 OIDC identity scope（绝不开放全系统业务 scope）
        List<string> scopeCeiling;
        try
        {
            scopeCeiling = await GetCimDScopeCeilingAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load CIMD scope ceiling (transient)");
            return CimDResolveResult.Fail(true, "Failed to resolve allowed scopes for CIMD client (transient).");
        }
        var parsed = CimDMetadataParser.ParseMetadata(fetch.Body!, clientIdUrl, clientIdUrl, scopeCeiling);
        if (parsed.NeedsJwks)
        {
            if (!_rateLimiter.TryAcquire(parsed.JwksUriToFetch!))
            {
                _logger.LogWarning("CIMD jwks_uri outbound rate limit exceeded for url {JwksUri}", parsed.JwksUriToFetch);
                return CimDResolveResult.Fail(true, "CIMD jwks_uri outbound rate limit exceeded for target host.");
            }
            var jwksFetch = await _fetcher.FetchJsonAsync(parsed.JwksUriToFetch!, cancellationToken);
            if (!jwksFetch.Succeeded)
                return CimDResolveResult.Fail(jwksFetch.IsTransient, jwksFetch.Error);
            parsed = CimDMetadataParser.ApplyJwksDocument(parsed.Entry!, jwksFetch.Body!);
        }

        if (!parsed.Succeeded || parsed.Entry == null)
            return CimDResolveResult.Fail(false, parsed.Error);

        // 4. 仅成功且合法的文档才写正缓存（尊重 Cache-Control max-age，clamp 到本地上下限；no-store 不写）
        if (!fetch.NoStore)
        {
            var ttlSeconds = fetch.MaxAgeSeconds is int maxAge
                ? Math.Clamp(maxAge, CacheMinTtlSeconds, CacheMaxTtlSeconds)
                : CacheMinTtlSeconds;
            try
            {
                await _mux.GetDatabase().StringSetAsync(cacheKey, JsonSerializer.Serialize(parsed.Entry), TimeSpan.FromSeconds(ttlSeconds));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed writing CIMD positive cache to Redis (login continues)");
            }
        }

        return CimDResolveResult.Ok(parsed.Entry);
    }

    async Task<List<string>> GetCimDScopeCeilingAsync(CancellationToken cancellationToken = default)
    {
        var resources = await _resourceStore.GetAllResourcesAsync();
        var mcpScopeNames = await _mcpCatalog.GetScopeNamesAsync(cancellationToken);
        var mcpScopes = resources.ApiScopes
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Name) && mcpScopeNames.Contains(s.Name))
            .Select(s => s.Name);
        var identityScopes = resources.IdentityResources
            .Where(i => i.Enabled && (i.Name == "openid" || i.Name == "profile"))
            .Select(i => i.Name);
        return mcpScopes.Concat(identityScopes).Distinct(StringComparer.Ordinal).ToList();
    }
}
