// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Infrastructure.Seeding;

/// <summary>
/// 内置权限目录：各系统的菜单、Element、Api 写成一份声明式数据，首次播种和存量库补齐用的是同一份，由 <see cref="PermissionSeeder"/> 收敛到库里。
/// <para>新增一个权限怎么写：</para>
/// <list type="number">
/// <item>在 <see cref="ElementPermissionCodes"/> 加权限码。Api 的码必须与端点校验时用的码一致：<c>[MasaAuthorize]</c> 不写 Code 时按请求路径推导，
/// 写了显式 Code（如多个读端点共用一个查看权限）时由授权处理器补 <c>{appId}.</c> 前缀；两种都要像 <c>OnlineUserAuthorizationTests</c> 那样用测试固定。</item>
/// <item>在对应系统里加声明：接口用 <c>t.Api</c>，授予入口用 <c>t.Element(binds: api)</c>，页面用 <c>t.Menu(ensure: true)</c>（要让已初始化的库也拿到的新页面）。</item>
/// <item>不用再写任何"补存量库"的代码：<c>Ensure</c> 的行缺了会在启动时补上，规则见 <see cref="PermissionTreeBuilder"/>。</item>
/// <item>已发布的行不要改 AppId / Code：存量库按 <c>(SystemId, AppId, Code)</c> 认行，改了会被当成新行再补一份。</item>
/// </list>
/// </summary>
internal static class PermissionCatalog
{
    /// <summary>
    /// 全部系统的目录，顺序即播种顺序。<paramref name="webIdOf"/> / <paramref name="serviceIdOf"/> 给出项目的 Web / 服务应用 Id
    /// （生产环境取自 <c>IMasaStackConfig.GetWebId / GetServiceId</c>）；只有 Auth 有接口权限，其他系统不会取服务应用 Id。
    /// </summary>
    public static IReadOnlyList<PermissionSystemSpec> Build(
        Func<MasaStackProject, string> webIdOf, Func<MasaStackProject, string> serviceIdOf) =>
    [
        Auth(webIdOf(MasaStackProject.Auth), serviceIdOf(MasaStackProject.Auth)),
        Pm(webIdOf(MasaStackProject.PM)),
        Dcc(webIdOf(MasaStackProject.DCC)),
        Mc(webIdOf(MasaStackProject.MC)),
        Scheduler(webIdOf(MasaStackProject.Scheduler)),
        Tsc(webIdOf(MasaStackProject.TSC)),
        Alert(webIdOf(MasaStackProject.Alert)),
    ];

    static PermissionSystemSpec Auth(string webId, string serviceId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.Auth.Name, webId, serviceId);

        // 接口权限：端点上的 [MasaAuthorize]（不写 Code）按请求路径推导出 {serviceId}.{Code}，与这里的 ReplenishCode 匹配，
        // 所以这类 Code 必须与路径推导结果一致；写显式 Code 的端点（在线用户查看）由处理器补同样的 {serviceId}. 前缀后匹配。
        // 两类都由 OnlineUserAuthorizationTests 固定
        var teamAddApi = t.Api("TeamAdd", ElementPermissionCodes.ApiTeamAdd, order: 1);
        var impersonateApi = t.Api("UserImpersonate", ElementPermissionCodes.ApiUserImpersonate, order: 2);
        var onlineUserKickApi = t.Api("OnlineUserKick", ElementPermissionCodes.ApiOnlineUserKick, order: 1);
        var onlineUserViewApi = t.Api("OnlineUserView", ElementPermissionCodes.ApiOnlineUserView, order: 2);

        var agentCreateApi = t.Api("AgentCreate", ElementPermissionCodes.ApiAgentCreate, order: 1);
        var agentUpdateApi = t.Api("AgentUpdate", ElementPermissionCodes.ApiAgentUpdate, order: 2);
        var agentTransferOwnerApi = t.Api("AgentTransferOwner", ElementPermissionCodes.ApiAgentTransferOwner, order: 3);
        var agentRoleApi = t.Api("AgentRole", ElementPermissionCodes.ApiAgentRole, order: 4);
        var agentControlApi = t.Api("AgentControl", ElementPermissionCodes.ApiAgentControl, order: 5);

        // MCP 只读工具的 scope 与 RBAC 权限（mcp 分组）不再写在本静态目录：
        // 统一由 McpResourceRegistrationService 按 [McpToolScope] 声明幂等维护，与外部业务服务注册走同一条通道。

        return t.Build(
            t.Menu("User", "user", order: 1, url: "User", icon: "mdi-account-circle", children:
            [
                t.Element("AccountUpdate", ElementPermissionCodes.UserAccountUpdate, order: 1),
                // 模拟登录：授权树只渲染 Menu/Element，所以和 team.add 一样用 Element 作为授予入口，再绑定 Api 权限
                t.Element("UserImpersonate", ElementPermissionCodes.UserImpersonate, order: 2, binds: impersonateApi),
            ]),
            t.Menu("RolePermission", "RolePermission", order: 2, icon: "mdi-shield-half-full", children:
            [
                t.Menu("Role", "role", order: 1, url: "role"),
                t.Menu("Permission", "permission", order: 2, url: "permission/index"),
            ]),
            t.Menu("Team", "team", order: 3, url: "team/index", icon: "mdi-account-multiple", children:
            [
                t.Element("TeamAdd", ElementPermissionCodes.TeamAdd, order: 1, binds: teamAddApi),
            ]),
            t.Menu("Organization", "org", order: 4, url: "organization/index", icon: "mdi-file-tree-outline"),
            t.Menu("SSO", "sso", order: 5, icon: "mdi-card-account-details-outline", children:
            [
                t.Menu("UserClaim", "userClaim", order: 1, url: "sso/userClaim"),
                t.Menu("IdentityResource", "IdentityResource", order: 2, url: "sso/identityResource"),
                t.Menu("ApiScope", "ApiScope", order: 3, url: "sso/apiScope"),
                t.Menu("ApiResource", "ApiResource", order: 4, url: "sso/apiResource"),
                t.Menu("Client", "Client", order: 5, url: "sso/client"),
                t.Menu("CustomLogin", "CustomLogin", order: 6, url: "sso/customLogin"),
            ]),
            t.Menu("ThirdPartyIdp", "thirdPartyIdp", order: 6, url: "thirdPartyIdp", icon: "mdi-arrange-bring-forward"),
            t.Menu("Position", "position", order: 7, url: "organization/position", icon: "mdi-post"),
            t.Menu("OperationLog", "operationLog", order: 8, url: "operationLog", icon: "mdi-record-circle"),
            t.Menu("Webhook", "Webhook", order: 9, url: "webhook", icon: "mdi-webhook"),
            // 在线用户管理页面（随踢人功能新增，所以 ensure: true）：菜单 + "踢下线"按钮 Element，Element 绑定 Api（team.add / api.team.create 同构），
            // 普通角色经授权树拿到 Element（连带绑定的 Api），内置 admin 走全部权限缓存
            t.Menu("OnlineUser", "onlineUser", order: 10, url: "onlineUser", icon: "mdi-account-clock-outline", ensure: true, children:
            [
                // 查看与踢人分开授予：查看 Element 连带 api.online-user.view（列表与会话明细共用），
                // 只拿到踢人 Element 的角色能调踢人接口，但读不到会话明细与登录 IP
                t.Element("OnlineUserView", ElementPermissionCodes.OnlineUserView, order: 1, binds: onlineUserViewApi),
                t.Element("OnlineUserKick", ElementPermissionCodes.OnlineUserKick, order: 2, binds: onlineUserKickApi),
            ]),
            // Agent 目录按写操作粒度授权（创建凭据 / 资料与来源白名单 / 转移 Owner / 角色 / 启停与保护方式强管控）；
            // 列表与详情仅要求登录（[Authorize]），页面入口由本菜单权限控制，不单独维护 AgentView 查看权限
            t.Menu("Agent", "agent", order: 11, url: "agent/index", icon: "mdi-robot-outline", ensure: true, children:
            [
                t.Element("AgentCreate", ElementPermissionCodes.AgentCreate, order: 1, binds: agentCreateApi),
                t.Element("AgentUpdate", ElementPermissionCodes.AgentUpdate, order: 2, binds: agentUpdateApi),
                t.Element("AgentTransferOwner", ElementPermissionCodes.AgentTransferOwner, order: 3, binds: agentTransferOwnerApi),
                t.Element("AgentRole", ElementPermissionCodes.AgentRole, order: 4, binds: agentRoleApi),
                t.Element("AgentControl", ElementPermissionCodes.AgentControl, order: 5, binds: agentControlApi),
            ]));
    }

    static PermissionSystemSpec Pm(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.PM.Name, webId);
        return t.Build(
            t.Menu("Overview", "Overview", order: 1, url: "Overview", icon: "mdi-flag"),
            t.Menu("Team", "Team", order: 2, url: "Team", icon: "mdi-account-group-outline"));
    }

    static PermissionSystemSpec Dcc(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.DCC.Name, webId);
        return t.Build(
            t.Menu("Overview", "Overview", order: 1, url: "Overview", icon: "mdi-flag"),
            t.Menu("Team", "Team", order: 2, url: "Team", icon: "mdi-account-group-outline"),
            t.Menu("PublicConfig", "PublicConfig", order: 3, url: "Public", icon: "mdi-earth"),
            t.Menu("LabelManagement", "Label", order: 4, url: "Label", icon: "mdi-label"));
    }

    static PermissionSystemSpec Mc(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.MC.Name, webId);
        return t.Build(
            t.Menu("ChannelManagement", "channelManagement", order: 1, url: "channels/channelManagement", icon: "mdi-email-outline"),
            t.Menu("MessageManagement", "messageManagement", order: 2, icon: "fa:fas fa-tasks", children:
            [
                t.Menu("SendMessage", "sendMessage", order: 1, url: "messageTasks/sendMessage"),
                t.Menu("MessageRecord", "messageRecord", order: 2, url: "messageRecords/messageRecordManagement"),
            ]),
            t.Menu("MessageTemplate", "messageTemplate", order: 3, icon: "mdi-collage", children:
            [
                t.Menu("Sms", "sms", order: 1, url: "messageTemplates/smsTemplateManagement"),
                t.Menu("Email", "email", order: 2, url: "messageTemplates/emailTemplateManagement"),
                t.Menu("WebsiteMessage", "websiteMessage", order: 3, url: "messageTemplates/websiteMessageTemplateManagement"),
            ]),
            t.Menu("ReceiverGroup", "receiverGroup", order: 4, url: "receiverGroups/receiverGroupManagement", icon: "fa:fas fa-object-ungroup"));
    }

    static PermissionSystemSpec Scheduler(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.Scheduler.Name, webId);
        return t.Build(
            t.Menu("Job", "Job", order: 1, url: "Job", icon: "mdi-account-group-outline"),
            t.Menu("ResourceFiles", "scheduler.resource", order: 2, url: "resource", icon: "mdi-file-document-outline"));
    }

    static PermissionSystemSpec Tsc(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.TSC.Name, webId);
        return t.Build(
            t.Menu("Team", "Team", order: 1, url: "team", icon: "mdi-account-group-outline"),
            // Dashboard 暂不播种：t.Menu("Dashboard", "Dashboard", order: 2, url: "dashboard", icon: "mdi-view-dashboard"),
            t.Menu("Log", "Log", order: 3, url: "log", icon: "mdi-file-search"),
            t.Menu("Trace", "Trace", order: 4, url: "trace", icon: "mdi-chart-timeline-variant"));
    }

    static PermissionSystemSpec Alert(string webId)
    {
        var t = new PermissionTreeBuilder(MasaStackProject.Alert.Name, webId);
        return t.Build(
            t.Menu("AlarmRule", "AlarmRule", order: 1, url: "alarmRules", icon: "mdi-bell-outline"),
            t.Menu("AlarmHistory", "AlarmHistory", order: 2, url: "alarmHistory", icon: "mdi-chart-box"),
            t.Menu("WebHook", "WebHook", order: 3, url: "webHook", icon: "mdi-earth"));
    }
}
