// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Stores;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;

namespace Masa.Auth.Web.Sso.Infrastructure.Agents;

/// <summary>
/// <see cref="IClientStore"/> 最外层装饰器（包在 <see cref="CimDClientStore"/> 外）：
/// 对绑定了 Agent 的预注册 Client，返回的内存副本中 <c>AllowedScopes</c> 合并所有启用中的 MCP scope，
/// 使新建 Agent（DB 中 <c>AllowedScopes</c> 为空）和手工绑定已有 Client 的 Agent 无需逐个维护 Client scope 即可请求任意已注册 MCP 的 scope；
/// 实际能否换到某工具权限仍由资源服务器 RBAC / OBO 的 <c>GrantedScopes ∩ subject_token</c> 裁剪把关。
/// 普通未绑定 Agent 的 Client 与动态 CIMD Client 原样返回、完全不改动。
/// </summary>
public sealed class AgentMcpClientStore : IClientStore
{
    readonly CimDClientStore _inner;
    readonly IAgentCatalogClient _agentCatalog;
    readonly IMcpResourceCatalog _mcpCatalog;
    readonly ILogger<AgentMcpClientStore> _logger;

    public AgentMcpClientStore(
        CimDClientStore inner,
        IAgentCatalogClient agentCatalog,
        IMcpResourceCatalog mcpCatalog,
        ILogger<AgentMcpClientStore> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _agentCatalog = agentCatalog ?? throw new ArgumentNullException(nameof(agentCatalog));
        _mcpCatalog = mcpCatalog ?? throw new ArgumentNullException(nameof(mcpCatalog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<Client> FindClientByIdAsync(string clientId)
    {
        var client = await _inner.FindClientByIdAsync(clientId);
        if (client == null || string.IsNullOrEmpty(client.ClientId) || CimDClientMarker.IsDynamicCimd(client))
            return client!;

        try
        {
            var agent = await _agentCatalog.ResolveAsync(client.ClientId);
            if (agent == null) return client;

            var mcpScopes = await _mcpCatalog.GetScopeNamesAsync();
            if (mcpScopes.Count == 0) return client;

            // 克隆副本后重设新列表，绝不原地修改 inner 返回对象及其 AllowedScopes 引用
            var copy = client.Adapt<Client>();
            copy.AllowedScopes = (copy.AllowedScopes ?? new List<string>())
                .Concat(mcpScopes)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return copy;
        }
        catch (Exception ex)
        {
            // Agent 目录/Redis 读取失败：保守返回未扩充的原始 Client（不放大任何原有权限）
            _logger.LogWarning(ex, "Failed enriching AllowedScopes for Agent client {ClientId}; returning original client scopes", client.ClientId);
            return client;
        }
    }
}
