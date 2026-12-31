// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Claims;
using Masa.Auth.Mcp.AspNetCore;

namespace Masa.Auth.Service.Admin.Mcp;

/// <summary>Auth Admin 自身 <c>/mcp</c> 使用的本地权限检查器：进程内直接调用 <see cref="IMcpPermissionEvaluator"/>，不经过 HTTP。</summary>
public sealed class LocalMcpToolPermissionChecker : IMcpToolPermissionChecker
{
    readonly IMcpPermissionEvaluator _evaluator;
    readonly string _appId;

    public LocalMcpToolPermissionChecker(IMcpPermissionEvaluator evaluator, string appId)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _appId = string.IsNullOrWhiteSpace(appId) ? throw new ArgumentException("appId 不能为空。", nameof(appId)) : appId;
    }

    public Task<McpPermissionDecision> CheckAsync(ClaimsPrincipal user, string requiredScope, CancellationToken cancellationToken = default) =>
        _evaluator.CheckAsync(
            _appId,
            user?.FindFirst("sub")?.Value,
            user?.FindFirst("agent_id")?.Value,
            requiredScope,
            cancellationToken);
}
