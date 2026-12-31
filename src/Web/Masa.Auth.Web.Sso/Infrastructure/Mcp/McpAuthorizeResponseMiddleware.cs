// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Extensions;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Microsoft.AspNetCore.WebUtilities;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// 授权端点响应头中间件（置于 UseIdentityServer 之前）：通过 OnStarting 仅处理 302 Location 头，绝不缓冲或改写 HTML 响应体。
/// 1. RFC 9207：向回调 query（含 code/error）幂等追加 iss 参数。
/// 2. CIMD 防开放重定向兜底：CIMD 失败标记时禁止跳外部地址，强制回本站错误页。
/// </summary>
public sealed class McpAuthorizeResponseMiddleware
{
    readonly RequestDelegate _next;

    public McpAuthorizeResponseMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var isAuthorizeEndpoint = path.Equals("/connect/authorize", StringComparison.OrdinalIgnoreCase)
                                  || path.Equals("/connect/authorize/callback", StringComparison.OrdinalIgnoreCase);
        if (!isAuthorizeEndpoint)
        {
            await _next(context);
            return;
        }

        var issuer = context.GetIdentityServerIssuerUri();
        context.Response.OnStarting(() =>
        {
            ApplyLocation(context, issuer);
            return Task.CompletedTask;
        });

        await _next(context);
    }

    static void ApplyLocation(HttpContext context, string issuer)
    {
        var response = context.Response;
        if (response.StatusCode != StatusCodes.Status302Found) return;

        var location = response.Headers.Location.ToString();
        if (string.IsNullOrWhiteSpace(location)) return;

        if (context.Items.ContainsKey(CimDClientStore.CimdFailureFlagKey))
        {
            if (location.StartsWith("//", StringComparison.Ordinal) || IsExternalAbsoluteUri(location, context.Request))
                response.Headers.Location = "/error/500";
            return;
        }

        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        if (HasQueryKey(uri.Query, "code") || HasQueryKey(uri.Query, "error"))
            response.Headers.Location = AppendQueryParameter(location, "iss", issuer);
    }

    static bool IsExternalAbsoluteUri(string location, HttpRequest request) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri)
        && !uri.Host.Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase);

    static bool HasQueryKey(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        try
        {
            var parsed = QueryHelpers.ParseQuery(query.StartsWith('?') ? query : "?" + query);
            return parsed.ContainsKey(key);
        }
        catch
        {
            return false;
        }
    }

    static string AppendQueryParameter(string url, string key, string value)
    {
        var qIndex = url.IndexOf('?');
        var queryPart = qIndex >= 0 ? url[(qIndex + 1)..].Split('#')[0] : "";
        if (HasQueryKey(queryPart, key)) return url;

        var fragmentIndex = url.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? url[fragmentIndex..] : "";
        var baseUrl = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
        return QueryHelpers.AddQueryString(baseUrl, key, value) + fragment;
    }
}
