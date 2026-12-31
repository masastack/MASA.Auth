// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// MCP 工具级授权前置层（位于 <c>UseAuthorization</c> 之后、MCP SDK 端点之前）：
/// 按 <see cref="McpToolScopeCatalog"/> 查工具所需 scope 做 OAuth scope step-up（缺 scope 返回 403 <c>insufficient_scope</c> 并点名缺失 scope）。
/// 若宿主向 DI 注册了 <see cref="IMcpToolPermissionChecker"/>，再经它做主体 RBAC（不通过返回 403 <c>access_denied</c>，不触发客户端重新换票）；
/// 未注册该插件时只做 OAuth scope 校验。
/// 支持单个 JSON-RPC 请求与 batch 数组；非 <c>tools/call</c> 方法原样放行给 SDK；目录未收录的 <c>tools/call</c> 工具名一律 fail-closed 拒绝（防目录漏扫导致 RBAC/scope 绕过）。
/// </summary>
public sealed class McpToolAuthorizationMiddleware
{
    const int MaxBodyBytes = 1024 * 1024;

    readonly RequestDelegate _next;
    readonly ILogger<McpToolAuthorizationMiddleware> _logger;

    public McpToolAuthorizationMiddleware(RequestDelegate next, ILogger<McpToolAuthorizationMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(
        HttpContext context,
        McpToolScopeCatalog catalog,
        MasaAuthMcpOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);

        if (!IsMcpPath(context.Request.Path, options.Path) || !HttpMethods.IsPost(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var toolNames = await TryReadToolNamesAsync(context);
        if (toolNames == null)
        {
            _logger.LogWarning("MCP POST body exceeds limit for subject {Sub}; rejecting request", context.User.FindFirst(McpClaimNames.Sub)?.Value);
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (toolNames.Count == 0)
        {
            await _next(context);
            return;
        }

        var uncataloguedTools = toolNames.Where(n => catalog.ScopeForTool(n) == null).Distinct(StringComparer.Ordinal).ToList();
        if (uncataloguedTools.Count > 0)
        {
            _logger.LogWarning("MCP tools/call names not found in McpToolScopeCatalog (fail-closed deny): {ToolNames} for subject {Sub}",
                string.Join(", ", uncataloguedTools), context.User.FindFirst(McpClaimNames.Sub)?.Value);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "access_denied", error_description = "工具未在 MCP scope 目录中声明" }, cancellationToken: context.RequestAborted);
            return;
        }

        var missingScopes = new List<string>();
        var requiredScopes = new List<string>();
        foreach (var toolName in toolNames)
        {
            var scope = catalog.ScopeForTool(toolName)!;
            if (!requiredScopes.Contains(scope, StringComparer.Ordinal)) requiredScopes.Add(scope);
            if (!McpAuthResponses.HasScope(context.User, scope) && !missingScopes.Contains(scope, StringComparer.Ordinal))
                missingScopes.Add(scope);
        }

        if (missingScopes.Count > 0)
        {
            _logger.LogInformation("MCP tools/call missing required scopes {MissingScopes} for subject {Sub}", string.Join(' ', missingScopes), context.User.FindFirst(McpClaimNames.Sub)?.Value);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers["WWW-Authenticate"] = McpAuthResponses.BuildInsufficientScopeHeader(
                McpAuthResponses.BuildResourceMetadataUri(context.Request), missingScopes);
            return;
        }

        var permissionChecker = context.RequestServices.GetService<IMcpToolPermissionChecker>();
        if (requiredScopes.Count == 0 || permissionChecker == null)
        {
            await _next(context);
            return;
        }

        foreach (var requiredScope in requiredScopes)
        {
            McpPermissionDecision decision;
            try
            {
                decision = await permissionChecker.CheckAsync(context.User, requiredScope, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MCP RBAC checker threw for scope {Scope}; denying request (fail-closed)", requiredScope);
                decision = McpPermissionDecision.Deny("权限校验失败，请稍后重试");
            }

            if (!decision.Allowed)
            {
                _logger.LogWarning("MCP tool denied by RBAC for scope {Scope} and subject {Sub}: {Reason}", requiredScope, context.User.FindFirst(McpClaimNames.Sub)?.Value, decision.Reason);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new { error = "access_denied", error_description = decision.Reason }, cancellationToken: context.RequestAborted);
                return;
            }
        }

        await _next(context);
    }

    static bool IsMcpPath(PathString path, string mcpPath) =>
        path.Equals(mcpPath, StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments(mcpPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>读取请求体并提取工具名。返回 null 表示超出 body 大小上限（拒绝）；空列表表示非 tools/call 或非法 JSON（交下游 SDK 处理协议错误）。</summary>
    static async Task<IReadOnlyList<string>?> TryReadToolNamesAsync(HttpContext context)
    {
        if (context.Request.ContentLength is 0) return Array.Empty<string>();

        context.Request.EnableBuffering();
        try
        {
            if (context.Request.ContentLength > MaxBodyBytes) return null;

            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, 0, chunk.Length, context.RequestAborted)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBodyBytes) return null;
            }
            if (buffer.Length == 0) return Array.Empty<string>();

            using var payload = new MemoryStream(buffer.GetBuffer(), 0, (int)buffer.Length, writable: false);
            using var reader = new StreamReader(payload, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            return ExtractToolNames(body);
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
        finally
        {
            if (context.Request.Body.CanSeek) context.Request.Body.Position = 0;
        }
    }

    /// <summary>解析单个 JSON-RPC 对象或 batch 数组中所有 <c>tools/call</c> 的工具名（非工具调用或格式非法返回空列表）。</summary>
    public static IReadOnlyList<string> ExtractToolNames(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var single = ExtractFromCallElement(root);
                return single != null ? new[] { single } : Array.Empty<string>();
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var name = ExtractFromCallElement(item);
                    if (name != null) names.Add(name);
                }
                return names;
            }

            return Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    static string? ExtractFromCallElement(JsonElement element)
    {
        if (!element.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String
            || !string.Equals(method.GetString(), "tools/call", StringComparison.Ordinal))
            return null;
        if (!element.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            return null;
        if (!parameters.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            return null;
        return name.GetString();
    }
}
