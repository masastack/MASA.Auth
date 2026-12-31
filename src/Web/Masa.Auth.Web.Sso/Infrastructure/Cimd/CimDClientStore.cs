// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Stores;
using Masa.Auth.Web.Sso.Infrastructure.Stores;

namespace Masa.Auth.Web.Sso.Infrastructure.Cimd;

/// <summary>
/// IClientStore 链路的 CIMD 内层包装（最外层由 <c>AgentMcpClientStore</c> 处理绑定 Agent 的 Client scope）：预注册 Client 永远优先；未命中且为 URL 型 client_id 时走 CIMD 解析。
/// CIMD 失败时返回 Enabled=false 占位 Client 并记录失败类型到 HttpContext.Items（供错误状态码/防跳转处理）。
/// </summary>
public sealed class CimDClientStore : IClientStore
{
    /// <summary>HttpContext.Items 键：本次请求发生了 CIMD 解析/校验失败（bool）。</summary>
    public static readonly object CimdFailureFlagKey = new();

    /// <summary>HttpContext.Items 键：本次 CIMD 失败是否为瞬时失败（bool）。</summary>
    public static readonly object CimdTransientItemKey = new();

    readonly MasaClientStore _inner;
    readonly CimDMetadataResolver _resolver;
    readonly IHttpContextAccessor _httpContextAccessor;

    public CimDClientStore(
        MasaClientStore inner,
        CimDMetadataResolver resolver,
        IHttpContextAccessor httpContextAccessor)
    {
        _inner = inner;
        _resolver = resolver;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<Client> FindClientByIdAsync(string clientId)
    {
        var preRegistered = await _inner.FindClientByIdAsync(clientId);
        // MasaClientStore 未命中返回 new()（ClientId 为 null），因此必须检查 ClientId 非空才算命中预注册
        if (preRegistered != null && !string.IsNullOrEmpty(preRegistered.ClientId))
        {
            CimDClientMarker.ClearMarker(preRegistered);
            return preRegistered;
        }

        if (string.IsNullOrWhiteSpace(clientId) || !ClientIdUrlValidator.LooksLikeUrlClientId(clientId))
        {
            // MasaClientStore 未命中返回 Enabled=true 的空壳 Client，必须显式返回 Enabled=false 让 IS4 判 unknown client
            return new Client { ClientId = clientId, Enabled = false, RedirectUris = new List<string>() };
        }

        CimDResolveResult resolved;
        try
        {
            resolved = await _resolver.ResolveAsync(clientId);
        }
        catch
        {
            resolved = CimDResolveResult.Fail(true, "Unexpected CIMD resolution error.");
        }
        if (resolved.Success && resolved.Entry != null)
        {
            return resolved.Entry.ToIs4Client();
        }

        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext != null)
        {
            httpContext.Items[CimdFailureFlagKey] = true;
            httpContext.Items[CimdTransientItemKey] = resolved.IsTransient;
        }

        // Enabled=false 使 IS4 FindEnabledClientByIdAsync 判客户端无效（token 端点 invalid_client；authorize 回本站 ErrorUrl）
        return new Client
        {
            ClientId = clientId,
            Enabled = false,
            RedirectUris = new List<string>()
        };
    }
}

/// <summary>动态 CIMD 客户端在内存临时 IS4 Client.Properties 上的内部标记（仅标识临时 Client，不进入持久配置或 JWT）。</summary>
public static class CimDClientMarker
{
    const string InternalMarkerProperty = "masa.internal.is_dynamic_cimd";

    public static bool IsDynamicCimd(Client? client) =>
        client?.Properties != null
        && client.Properties.TryGetValue(InternalMarkerProperty, out var value)
        && value == "true";

    public static void MarkDynamicCimd(Client client)
    {
        client.Properties ??= new Dictionary<string, string>();
        client.Properties[InternalMarkerProperty] = "true";
    }

    public static void ClearMarker(Client? client)
    {
        if (client?.Properties != null)
        {
            client.Properties.Remove(InternalMarkerProperty);
        }
    }
}
