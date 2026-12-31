// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// 声明一个 MCP 工具调用所需的 OAuth scope（同时作为 RBAC <c>Api</c> 权限的 <c>Code</c>）。
/// 标在 <c>[McpServerTool]</c> 方法上（或工具类上作为类内默认 scope），启动时由 <see cref="McpToolScopeCatalog"/> 自动收集，
/// 无需在 Auth 或公共契约里维护任何工具名→scope 的映射表。
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class McpToolScopeAttribute : Attribute
{
    public McpToolScopeAttribute(string scope)
    {
        Scope = scope;
    }

    /// <summary>工具所需的 OAuth scope 名称（非空且不能含空白字符）。</summary>
    public string Scope { get; }
}
