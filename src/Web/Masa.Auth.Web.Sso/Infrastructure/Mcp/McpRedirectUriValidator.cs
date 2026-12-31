// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Models;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// 重定向 URI 校验：普通预注册客户端直接委托 IS4 原生 StrictRedirectUriValidator（保持原有精确匹配行为不变）；
/// 仅动态 CIMD 客户端启用 loopback 随机端口匹配与 Ordinal 精确匹配规则。
/// </summary>
public sealed class McpRedirectUriValidator : IRedirectUriValidator
{
    readonly StrictRedirectUriValidator _inner;

    public McpRedirectUriValidator(StrictRedirectUriValidator inner)
    {
        _inner = inner;
    }

    public Task<bool> IsRedirectUriValidAsync(string requestedUri, Client client)
    {
        if (string.IsNullOrEmpty(requestedUri) || client?.RedirectUris == null)
            return Task.FromResult(false);

        if (!CimDClientMarker.IsDynamicCimd(client))
            return _inner.IsRedirectUriValidAsync(requestedUri, client);

        if (IsLoopbackHttpUri(requestedUri))
        {
            return Task.FromResult(client.RedirectUris.Any(reg => IsLoopbackMatch(reg, requestedUri)));
        }

        if (!requestedUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(false);
        return Task.FromResult(client.RedirectUris.Contains(requestedUri, StringComparer.Ordinal));
    }

    public Task<bool> IsPostLogoutRedirectUriValidAsync(string requestedUri, Client client) =>
        _inner.IsPostLogoutRedirectUriValidAsync(requestedUri, client);

    public static bool IsLoopbackHttpUri(string? uriStr)
    {
        if (string.IsNullOrWhiteSpace(uriStr)) return false;
        if (!Uri.TryCreate(uriStr, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || uriStr.Contains('#')) return false;
        return IsLoopbackHost(uri.Host);
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var h = host.Trim('[', ']');
        return h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || h.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLoopbackMatch(string registered, string requested)
    {
        if (!IsLoopbackHttpUri(registered) || !IsLoopbackHttpUri(requested)) return false;
        var r = new Uri(registered);
        var q = new Uri(requested);
        return r.Host.Equals(q.Host, StringComparison.OrdinalIgnoreCase)
               && string.Equals(r.AbsolutePath, q.AbsolutePath, StringComparison.Ordinal)
               && string.Equals(r.Query, q.Query, StringComparison.Ordinal);
    }
}
