// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Mcp.AspNetCore;

namespace Masa.Auth.Service.Admin.Mcp;

/// <summary>
/// MCP 主体权限判定器：供 Admin 本地 <c>IMcpToolPermissionChecker</c> 做 <c>/mcp</c> 工具 RBAC 判定，并由 Agent 目录同步批量计算 <c>GrantedScopes</c>。
/// 约定 RBAC <c>Api</c> 权限的 <c>Code</c> 与 OAuth scope 名同名（<c>Permission.ReplenishCode = "{appId}.{scope}"</c>）。
/// </summary>
public interface IMcpPermissionEvaluator
{
    /// <summary>
    /// 校验主体是否拥有 <paramref name="requiredScope"/> 权限：
    /// 自主 Agent（<paramref name="sub"/> 与 <paramref name="agentId"/> 解析为同一 Guid）按 Agent 角色权限判定（含 Element→Api 绑定展开）；
    /// 人类用户及 OBO 委派（<paramref name="sub"/> 为被委派用户 Id）按 <paramref name="sub"/> 用户在 <paramref name="appId"/> 下的 Api 权限码判定。
    /// 权限未配置或任何查询异常一律 fail-closed 返回拒绝。
    /// </summary>
    Task<McpPermissionDecision> CheckAsync(
        string appId, string? sub, string? agentId, string requiredScope, CancellationToken cancellationToken = default);

    /// <summary>
    /// 批量计算一组 Agent 当前经角色授予的 <c>Api</c> 权限 Code 集合（作为 OBO 换票源头裁剪用的 <c>GrantedScopes</c>）。
    /// 不存在的或已停用的 Agent 对应空列表；查询抛异常时向调用方抛出，由调用方做目录清理等 fail-closed 处理。
    /// </summary>
    Task<IReadOnlyDictionary<Guid, List<string>>> GetAgentScopeCodesAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken cancellationToken = default);
}
