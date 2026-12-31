// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

public class ElementPermissionCodes
{
    public static string TeamAdd { get; } = "team.add";
    public static string ApiTeamAdd { get; } = "api.team.create";
    public static string UserAccountUpdate = "user.account.update";

    /// <summary>模拟登录界面 Element 权限，经 BindApiPermission 关联 api.user.impersonate（同 <see cref="TeamAdd"/> 模式）。</summary>
    public static string UserImpersonate { get; } = "user.impersonate";

    /// <summary>模拟登录 API 权限；SSO 校验 actor 时使用。与 <see cref="UserImpersonate"/> 配对，同 <see cref="TeamAdd"/> / <see cref="ApiTeamAdd"/>。</summary>
    public static string ApiUserImpersonate { get; } = "api.user.impersonate";

    public static string ApiOnlineUserKick { get; } = "api.online-user.kick";

    /// <summary>在线用户页面"踢下线"按钮 Element 权限，经 BindApiPermission 关联 <see cref="ApiOnlineUserKick"/>（同 <see cref="TeamAdd"/> / <see cref="ApiTeamAdd"/> 模式）。</summary>
    public static string OnlineUserKick { get; } = "onlineUser.kick";

    /// <summary>查看在线用户的 Api 权限：在在线用户列表与会话明细两个读端点上以显式 Code 共用同一个权限码
    /// （<c>[MasaAuthorize("api.online-user.view")]</c>，由授权处理器补 <c>{appId}.</c> 前缀后与种子行的 ReplenishCode 匹配）。
    /// 用 const：特性参数必须是常量。读端点含会话明细、设备与登录 IP，只登录不能读，必须有此权限。</summary>
    public const string ApiOnlineUserView = "api.online-user.view";

    /// <summary>在线用户页面"查看" Element 权限（页面入口），经 BindApiPermission 关联 <see cref="ApiOnlineUserView"/>：
    /// 普通角色经授权树拿到 Element 即连带 Api；与"踢下线"（<see cref="OnlineUserKick"/>）分开授予，只查看不能踢人。</summary>
    public static string OnlineUserView { get; } = "onlineUser.view";

    // ---------------- Agent 身份与 MCP 工具权限管理 ----------------
    // API 码用 const 以便直接作为 [MasaAuthorize(...)] 特性参数（处理器会补 {serviceId}. 前缀，与种子 ReplenishCode 对齐）。

    public const string ApiAgentCreate = "api.agent.create";
    public const string ApiAgentUpdate = "api.agent.update";
    public const string ApiAgentTransferOwner = "api.agent.transfer-owner";
    public const string ApiAgentRole = "api.agent.role";
    public const string ApiAgentControl = "api.agent.control";

    public const string AgentCreate = "agent.create";
    public const string AgentUpdate = "agent.update";
    public const string AgentTransferOwner = "agent.transfer-owner";
    public const string AgentRole = "agent.role";
    public const string AgentControl = "agent.control";
}
