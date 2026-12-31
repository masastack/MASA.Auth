// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.ComponentModel;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;
using Masa.Auth.Service.Admin.Mcp.Models;
using Masa.Auth.Mcp.AspNetCore;
using ModelContextProtocol.Server;

namespace Masa.Auth.Service.Admin.Mcp.Tools;

[McpServerToolType]
public class PermissionDiagnosisTools(IEventBus eventBus, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "check_user_permission", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.PermissionRead)]
    [Description("判断指定用户在指定应用下是否拥有某个权限码（合并其角色与团队权限后的真实结果）。appId 是业务应用 AppId（权限定义里的 AppId），不是 OAuth ClientId；code 是该应用下的权限码。")]
    public Task<McpPermissionCheckResult> CheckUserPermissionAsync(Guid userId, string appId, string code)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "check_user_permission", AuthMcpScopes.PermissionRead, async () =>
        {
            var query = new AppPermissionAuthorizedQuery(appId, code, userId);
            try
            {
                await eventBus.PublishAsync(query);
                return new McpPermissionCheckResult
                {
                    UserId = userId,
                    AppId = appId,
                    Code = code,
                    Authorized = query.Result
                };
            }
            catch (UserFriendlyException ex)
            {
                return new McpPermissionCheckResult
                {
                    UserId = userId,
                    AppId = appId,
                    Code = code,
                    Authorized = false,
                    Message = $"权限码校验未完成（通常表示该应用下不存在此权限码，请确认 appId 是业务应用 AppId 而非 OAuth ClientId）：{ex.Message}"
                };
            }
        });
    }

    [McpServerTool(Name = "get_user_app_permissions", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.PermissionRead)]
    [Description("查询指定用户在指定应用下全部生效的权限 Code 列表（来自其角色与团队权限）。appId 是业务应用 AppId，不是 OAuth ClientId。可与 check_user_permission 交叉核对某权限为何缺失。")]
    public Task<List<string>> GetUserAppPermissionsAsync(Guid userId, string appId)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_user_app_permissions", AuthMcpScopes.PermissionRead, async () =>
        {
            var query = new AppPermissionCodeListQuery(appId, userId);
            await eventBus.PublishAsync(query);
            return query.Result;
        });
    }

    [McpServerTool(Name = "get_user_menus", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.PermissionRead)]
    [Description("查询指定用户在指定应用下可见的菜单树（Id、Name、Code、Url、Icon、Children），用于排查用户看不到某个菜单或入口的问题。appId 是业务应用 AppId，不是 OAuth ClientId。")]
    public Task<List<McpMenuItemDto>> GetUserMenusAsync(Guid userId, string appId)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_user_menus", AuthMcpScopes.PermissionRead, async () =>
        {
            var query = new AppMenuListQuery(appId, userId);
            await eventBus.PublishAsync(query);
            return query.Result.Adapt<List<McpMenuItemDto>>();
        });
    }
}
