// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

/// <summary>存于共享 Redis Hash（Admin 写、SSO 读）的 Agent 目录项：按 OAuth ClientId 索引 Agent 身份。</summary>
public class AgentCatalogEntry
{
    public Guid AgentId { get; set; }

    public string AgentCode { get; set; } = "";

    public bool AgentEnabled { get; set; }

    /// <summary>
    /// Agent 当前经角色授予的权限对应的 scope 码集合（由 Admin 同步维护，供 SSO OBO 换票源头裁剪 scope）。
    /// 默认空列表（未同步/未授予权限时为空，OBO 交集为空即拒签，fail-safe）。
    /// </summary>
    public List<string> GrantedScopes { get; set; } = new();
}
