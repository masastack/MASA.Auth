// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Masa.Auth.Mcp.AspNetCore;

sealed record McpAuditSubject(
    string? Sub,
    string? ClientId,
    string? AgentId,
    string? PrincipalType,
    string? ActSub,
    string? Jti,
    string Scopes)
{
    public static McpAuditSubject From(ClaimsPrincipal? user)
    {
        if (user is null) return new(null, null, null, null, null, null, "");
        return new McpAuditSubject(
            user.FindFirst(McpClaimNames.Sub)?.Value,
            user.FindFirst(McpClaimNames.ClientId)?.Value,
            user.FindFirst(McpClaimNames.AgentId)?.Value,
            user.FindFirst(McpClaimNames.PrincipalType)?.Value,
            TryReadActSub(user.FindFirst(McpClaimNames.Actor)?.Value),
            user.FindFirst(McpClaimNames.JwtId)?.Value,
            string.Join(' ', McpAuthResponses.ReadScopes(user).Distinct(StringComparer.Ordinal)));
    }

    internal static string? TryReadActSub(string? actJson)
    {
        if (string.IsNullOrWhiteSpace(actJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(actJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(McpClaimNames.Sub, out var sub)
                   && sub.ValueKind == JsonValueKind.String
                ? sub.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// MCP 工具调用执行审计：每次调用输出一条结构化日志（client_id、sub、act.sub、agent_id、jti、scopes、decision、outcome、latency_ms），
/// 由 OTel 管道带出 trace_id/span_id。绝不记录工具参数/返回值原文（可能含 PII 或凭据）。
/// </summary>
public static class McpToolAudit
{
    const string LoggerCategory = "Masa.Auth.Mcp.ToolAudit";

    public static async Task<T> ExecuteAsync<T>(
        IHttpContextAccessor httpContextAccessor,
        string toolName,
        string requiredScope,
        Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentNullException.ThrowIfNull(action);
        var httpContext = httpContextAccessor.HttpContext;
        var subject = McpAuditSubject.From(httpContext?.User);
        var logger = httpContext?.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory)
                     ?? NullLogger.Instance;
        var stopwatch = Stopwatch.StartNew();
        var scopeGranted = false;

        try
        {
            McpToolScope.RequireScope(httpContextAccessor, requiredScope);
            scopeGranted = true;
            var result = await action();
            Write(logger, toolName, requiredScope, subject, "allow", "success", stopwatch.ElapsedMilliseconds, null);
            return result;
        }
        catch (UnauthorizedAccessException ex)
        {
            Write(logger, toolName, requiredScope, subject, scopeGranted ? "allow" : "deny", "error", stopwatch.ElapsedMilliseconds, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            Write(logger, toolName, requiredScope, subject, "allow", "error", stopwatch.ElapsedMilliseconds, ex.GetType().Name);
            throw;
        }
    }

    static void Write(
        ILogger logger,
        string toolName,
        string requiredScope,
        McpAuditSubject subject,
        string decision,
        string outcome,
        long latencyMs,
        string? error)
    {
        if (decision == "allow" && outcome == "success")
        {
            logger.LogInformation(
                "MCP tool call tool={Tool} scope={RequiredScope} decision={Decision} outcome={Outcome} latency_ms={LatencyMs} sub={Sub} client_id={ClientId} agent_id={AgentId} principal_type={PrincipalType} act_sub={ActSub} jti={Jti} scopes={Scopes}",
                toolName, requiredScope, decision, outcome, latencyMs,
                subject.Sub, subject.ClientId, subject.AgentId, subject.PrincipalType, subject.ActSub, subject.Jti, subject.Scopes);
            return;
        }

        logger.LogWarning(
            "MCP tool call tool={Tool} scope={RequiredScope} decision={Decision} outcome={Outcome} latency_ms={LatencyMs} error={Error} sub={Sub} client_id={ClientId} agent_id={AgentId} principal_type={PrincipalType} act_sub={ActSub} jti={Jti} scopes={Scopes}",
            toolName, requiredScope, decision, outcome, latencyMs, error,
            subject.Sub, subject.ClientId, subject.AgentId, subject.PrincipalType, subject.ActSub, subject.Jti, subject.Scopes);
    }
}
