// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ModelContextProtocol.Server;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>
/// 当前 MCP Server 的工具→scope 目录：在启动时扫描指定程序集/类型中带 <c>[McpServerTool]</c> 的 public 方法及其 <see cref="McpToolScopeAttribute"/> 生成。
/// 用于 PRM <c>scopes_supported</c>、端点准入 scope 要求与 <c>tools/call</c> 工具级 scope step-up。
/// 任何已发现的工具未声明 <see cref="McpToolScopeAttribute"/>（方法级或类级）、scope 不符合 RFC 6749 scope-token 字符集、
/// 工具方法为非 public（MCP SDK 会注册非 public 工具但目录会漏扫）或工具名重复时，构造即抛 <see cref="InvalidOperationException"/>（fail-fast）。
/// </summary>
public sealed class McpToolScopeCatalog
{
    readonly Dictionary<string, string> _scopeByTool;

    public McpToolScopeCatalog(IEnumerable<Assembly> toolAssemblies)
        : this(ScanTypes((toolAssemblies ?? throw new ArgumentNullException(nameof(toolAssemblies))).SelectMany(GetLoadableTypes)))
    {
    }

    internal McpToolScopeCatalog(IEnumerable<Type> toolTypes)
        : this(ScanTypes(toolTypes))
    {
    }

    McpToolScopeCatalog(Dictionary<string, string> scopeByTool)
    {
        _scopeByTool = scopeByTool;
        AllScopes = scopeByTool.Values.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    /// <summary>本 MCP 资源支持的全部 scope（去重、字典序排序），供 PRM 与端点 scope 准入使用。</summary>
    public IReadOnlyList<string> AllScopes { get; }

    /// <summary>按工具名查所需 scope；未命中返回 null（中间件对未收录工具 fail-closed 拒绝）。</summary>
    public string? ScopeForTool(string? toolName) =>
        !string.IsNullOrEmpty(toolName) && _scopeByTool.TryGetValue(toolName, out var scope) ? scope : null;

    static IEnumerable<Type?> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types;
        }
    }

    static Dictionary<string, string> ScanTypes(IEnumerable<Type?> types)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in types.Where(t => t != null).Cast<Type>())
        {
            // MCP WithTools<T> 同时扫描 non-public 方法；本目录只收 public 工具方法，遇到非 public 工具必须启动报错而非静默漏保护
            foreach (var method in type.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>(inherit: true) == null) continue;
                throw new InvalidOperationException(
                    $"MCP 工具方法 '{type.FullName}.{method.Name}' 必须声明为 public，否则会被 MCP SDK 注册但无法被 scope 目录收录。");
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>(inherit: true);
                if (toolAttr == null) continue;

                var toolName = string.IsNullOrWhiteSpace(toolAttr.Name) ? method.Name : toolAttr.Name;
                var scope = (method.GetCustomAttribute<McpToolScopeAttribute>(inherit: true)
                             ?? type.GetCustomAttribute<McpToolScopeAttribute>(inherit: true))?.Scope;

                if (!IsValidScopeToken(scope))
                {
                    throw new InvalidOperationException(
                        $"MCP 工具 '{toolName}'（{type.FullName}.{method.Name}）的 [McpToolScope] 必须是 RFC 6749 合法 scope-token（非空且不含空白、双引号、反斜杠、控制字符或非 ASCII 字符）。");
                }

                if (!map.TryAdd(toolName, scope))
                {
                    throw new InvalidOperationException($"MCP 工具名 '{toolName}' 重复（{type.FullName}.{method.Name}），无法唯一确定所需 scope。");
                }
            }
        }

        return map;
    }

    // RFC 6749 scope-token = 1*( %x21 / %x23-5B / %x5D-7E )，避免引号/反斜杠/非 ASCII 拼入 WWW-Authenticate 破坏响应头
    static bool IsValidScopeToken([NotNullWhen(true)] string? scope) =>
        !string.IsNullOrEmpty(scope) &&
        scope.All(c => (int)c == 0x21 || ((int)c >= 0x23 && (int)c <= 0x5B) || ((int)c >= 0x5D && (int)c <= 0x7E));
}
