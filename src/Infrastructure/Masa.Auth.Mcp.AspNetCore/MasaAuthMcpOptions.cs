// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;

namespace Masa.Auth.Mcp.AspNetCore;

/// <summary>MCP 资源服务器的认证 scheme 名（SDK 内置，单进程一套 MCP 资源，外部业务服务无需关心默认值）。</summary>
public static class MasaAuthMcpSchemes
{
    /// <summary>对外的 MCP 策略 scheme（PolicyScheme）：验签走 Jwt、挑战走 MCP handler 输出 resource_metadata。</summary>
    public const string Policy = "mcp";

    /// <summary>MCP 专用 JWT 本地验签 scheme（严格校验 aud 为本 MCP 资源 canonical URI）。</summary>
    public const string Jwt = "mcp_jwt";

    /// <summary>撤销/有效性检查用的标准 OAuth 2.0 Token Introspection scheme（RFC 7662，由 SSO 统一判踢人/Agent 撤销水位线）。</summary>
    public const string Introspection = "mcp_introspection";
}

/// <summary>
/// <c>AddMasaAuthMcp</c> 的配置项。业务方最小只需提供 <see cref="Resource"/> 与 <see cref="Authority"/>（及工具程序集）。
/// 纯 OAuth 标准包：不直连 Redis、不内置远程 RBAC 客户端；撤销走标准内省，主体 RBAC 由宿主按需注册 <see cref="IMcpToolPermissionChecker"/>。
/// <para>保护边界：本 SDK 只对 <c>tools/call</c> 做工具级 scope/RBAC 保护，不为 Resources / Prompts 提供逐项 scope 保护（未扩展前宿主不要暴露它们）。</para>
/// </summary>
public sealed class MasaAuthMcpOptions
{
    /// <summary>MCP 资源的 canonical URI（RFC 8707 resource / JWT <c>aud</c>），必填绝对 URI。必须与在 Auth 注册的 <c>ApiResource.Name</c> 完全一致。</summary>
    public string Resource { get; set; } = "";

    /// <summary>授权服务器（MASA SSO）地址，用于拉取 OIDC 公钥/发现文档、校验 <c>iss</c> 与调用内省端点，必填绝对 http(s) URI。</summary>
    public string Authority { get; set; } = "";

    /// <summary>MCP HTTP 端点路径，默认 <c>/mcp</c>（须以 '/' 开头且非根路径，不含尾斜杠、查询串或片段）。根 PRM 位于 <c>/.well-known/oauth-protected-resource</c>。</summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>PRM 中的 <c>resource_name</c> 显示名；为空时回退为 <see cref="Resource"/>。</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// 扫描 <c>[McpServerTool]</c> + <c>[McpToolScope]</c> 的 public 工具方法所在程序集；为空时回退取入口程序集（回退扫描不到工具会启动 fail-fast）。
    /// 必须与宿主 <c>WithTools&lt;T&gt;</c> 实际注册的工具一致；工具方法必须为 public 且目录收录完整。
    /// </summary>
    public IList<Assembly> ToolAssemblies { get; } = new List<Assembly>();

    /// <summary>
    /// 标准内省（<c>/connect/introspect</c>）客户端 Id（可选）。为空时回退读进程根配置键 <c>IdentityServer:IntrospectionClientId</c>（注意 DCC 独立配置源需宿主显式赋给本属性）。
    /// 与 <see cref="IntrospectionClientSecret"/> 同时配置时，本地 JWT 验签通过后调 SSO 内省判撤销（SSO 钩子统一判踢人/Agent 水位线，内省异常/超时 fail-closed 401）；
    /// 未配置则只做本地 JWT 验签，撤销延迟到令牌自然过期（短 TTL 兜底）。
    /// </summary>
    public string? IntrospectionClientId { get; set; }

    /// <summary>内省客户端 Secret（建议经宿主从 DCC/环境变量显式读入或配置环境变量注入）。为空时回退读进程根配置键 <c>IdentityServer:IntrospectionClientSecret</c>。</summary>
    public string? IntrospectionClientSecret { get; set; }

    /// <summary>
    /// 内省结果缓存秒数（可选）：为空时读进程根配置键 <c>IdentityServer:IntrospectionCacheSeconds</c>，两者都无则默认 0（不读也不写缓存，撤销下一次请求即 401）。
    /// 调大可减少 SSO 往返，但撤销生效窗口随之变为 ≤ 该秒数。
    /// </summary>
    public int? IntrospectionCacheSeconds { get; set; }
}
