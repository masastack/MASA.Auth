// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Web.Sso.Infrastructure.Cimd;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>
/// /connect/token 响应后处理：CIMD 瞬时失败在发送前把 400/401 状态码调整为 503。
/// </summary>
public sealed class McpTokenResponseMiddleware
{
    readonly RequestDelegate _next;

    public McpTokenResponseMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.Equals("/connect/token", StringComparison.OrdinalIgnoreCase)
            || !HttpMethods.IsPost(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context);

            var statusCode = context.Response.StatusCode;
            var bytes = buffer.ToArray();

            // 瞬时 CIMD 失败改状态码无需重写 body
            if (context.Items.TryGetValue(CimDClientStore.CimdTransientItemKey, out var transientObj)
                && transientObj is true && (statusCode == 400 || statusCode == 401))
            {
                statusCode = StatusCodes.Status503ServiceUnavailable;
            }

            context.Response.StatusCode = statusCode;
            context.Response.Body = originalBody;
            context.Response.ContentLength = bytes.Length;
            if (bytes.Length > 0)
                await originalBody.WriteAsync(bytes, 0, bytes.Length);
        }
        catch
        {
            context.Response.Body = originalBody;
            throw;
        }
    }
}
