// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.ComponentModel;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Masa.Auth.Service.Admin.Infrastructure.Utils;
using Masa.Auth.Service.Admin.Mcp.Models;
using ModelContextProtocol.Server;

namespace Masa.Auth.Service.Admin.Mcp.Tools;

[McpServerToolType]
public class UserAndRoleQueryTools(IEventBus eventBus, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "search_users", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.UserRead)]
    [Description("按关键字（账号、姓名、显示名模糊匹配）、用户 ID、启用状态分页查询用户。返回的手机号、邮箱、账号均已脱敏；结果中的 Id 可用于 get_user_profile / get_user_roles / get_user_app_permissions 等工具。")]
    public Task<McpPagedResult<McpUserSummaryDto>> SearchUsersAsync(
        string? search = null,
        Guid? userId = null,
        bool? enabled = null,
        int page = 1,
        int pageSize = 20)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "search_users", AuthMcpScopes.UserRead, async () =>
        {
            var (p, ps) = NormalizePaging(page, pageSize);
            var query = new UsersQuery(p, ps, userId ?? Guid.Empty, enabled, null, null, search);
            await eventBus.PublishAsync(query);

            return new McpPagedResult<McpUserSummaryDto>
            {
                Total = query.Result.Total,
                Page = p,
                PageSize = ps,
                Items = query.Result.Items.Adapt<List<McpUserSummaryDto>>()
            };
        });
    }

    [McpServerTool(Name = "get_user_profile", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.UserRead)]
    [Description("查询单个用户的基础资料（账号、姓名、显示名、启用状态、部门、岗位、所属团队 Id 等）。userId 与 account 必须且只能传一个。不返回密码、身份证、地址；手机号/邮箱/账号已脱敏。查角色请配合 get_user_roles。")]
    public Task<McpUserProfileDto> GetUserProfileAsync(Guid? userId = null, string? account = null)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_user_profile", AuthMcpScopes.UserRead, async () =>
        {
            var hasUserId = userId.HasValue && userId.Value != Guid.Empty;
            var hasAccount = !string.IsNullOrWhiteSpace(account);
            if (hasUserId == hasAccount)
            {
                throw new InvalidOperationException("get_user_profile 的 userId 和 account 参数必须且只能提供一个。");
            }

            try
            {
                UserDetailDto? user;
                if (hasUserId)
                {
                    var query = new UserDetailQuery(userId!.Value);
                    await eventBus.PublishAsync(query);
                    user = query.Result;
                }
                else
                {
                    var query = new FindUserByAccountQuery(account!);
                    await eventBus.PublishAsync(query);
                    user = query.Result;
                }

                if (user == null)
                {
                    throw new InvalidOperationException("未找到指定用户，请检查 userId 或 account 是否正确。");
                }

                return MapProfile(user);
            }
            catch (UserFriendlyException ex)
            {
                throw new InvalidOperationException($"查询用户失败：{ex.Message}");
            }
        });
    }

    [McpServerTool(Name = "get_user_roles", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.UserRead)]
    [Description("查询指定用户当前已启用的角色列表（角色编码 Code、名称 Name、绑定时间 BindTime）。")]
    public Task<List<McpUserRoleDto>> GetUserRolesAsync(Guid userId)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_user_roles", AuthMcpScopes.UserRead, async () =>
        {
            var query = new UserRolesQuery(userId);
            await eventBus.PublishAsync(query);
            return query.Result.Adapt<List<McpUserRoleDto>>();
        });
    }

    [McpServerTool(Name = "search_roles", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.RoleRead)]
    [Description("按名称/Code 关键字、启用状态、客户端分页查询角色。返回角色 Id、Name、Code、类型、描述、Limit 配额，不含成员 PII。角色 Id 可用于 get_role_detail 和 get_role_users。")]
    public Task<McpPagedResult<McpRoleSummaryDto>> SearchRolesAsync(
        string? search = null,
        bool? enabled = null,
        string? clientId = null,
        int page = 1,
        int pageSize = 20)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "search_roles", AuthMcpScopes.RoleRead, async () =>
        {
            var (p, ps) = NormalizePaging(page, pageSize);
            var query = new GetRolesQuery(p, ps, search ?? "", enabled, clientId ?? "");
            await eventBus.PublishAsync(query);

            return new McpPagedResult<McpRoleSummaryDto>
            {
                Total = query.Result.Total,
                Page = p,
                PageSize = ps,
                Items = query.Result.Items.Select(r =>
                {
                    var dto = r.Adapt<McpRoleSummaryDto>();
                    dto.Type = r.Type.ToString();
                    return dto;
                }).ToList()
            };
        });
    }

    [McpServerTool(Name = "get_role_detail", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.RoleRead)]
    [Description("查询角色详情（权限关系 PermissionId/Effect、父子角色、团队 Id、关联客户端、配额与剩余可用数）。roleId 与 code 至少传一个，同时传时优先 roleId。为避免返回明文个人信息，本工具不返回成员列表；查角色成员请调用 get_role_users。")]
    public Task<McpRoleDetailDto> GetRoleDetailAsync(Guid? roleId = null, string? code = null)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_role_detail", AuthMcpScopes.RoleRead, async () =>
        {
            var id = roleId.GetValueOrDefault();
            if (id == Guid.Empty)
            {
                if (string.IsNullOrWhiteSpace(code))
                {
                    throw new InvalidOperationException("get_role_detail 的 roleId 和 code 至少要提供一个。");
                }

                var byCodeQuery = new RoleDetailByCodeQuery(code);
                await eventBus.PublishAsync(byCodeQuery);
                if (byCodeQuery.Result == null)
                {
                    throw new InvalidOperationException($"未找到编码为 {code} 的角色。");
                }
                id = byCodeQuery.Result.Id;
            }

            try
            {
                var detailQuery = new RoleDetailQuery(id);
                await eventBus.PublishAsync(detailQuery);
                if (detailQuery.Result == null)
                {
                    throw new InvalidOperationException("未找到指定角色，请检查 roleId 或 code 是否正确。");
                }

                var role = detailQuery.Result;
                var dto = role.Adapt<McpRoleDetailDto>();
                dto.Type = role.Type.ToString();
                dto.ParentRoleIds = role.ParentRoles.ToList();
                dto.ChildRoleIds = role.ChildrenRoles.ToList();
                dto.TeamIds = role.Teams.ToList();
                return dto;
            }
            catch (UserFriendlyException ex)
            {
                throw new InvalidOperationException($"查询角色详情失败：{ex.Message}");
            }
        });
    }

    [McpServerTool(Name = "get_role_users", ReadOnly = true)]
    [McpToolScope(AuthMcpScopes.RoleRead)]
    [Description("分页查询指定角色下的用户成员（账号/手机/邮箱均已脱敏）。拿到用户 Id 后可继续用 get_user_roles 或权限诊断工具。")]
    public Task<McpPagedResult<McpRoleMemberDto>> GetRoleUsersAsync(Guid roleId, int page = 1, int pageSize = 20)
    {
        return McpToolAudit.ExecuteAsync(httpContextAccessor, "get_role_users", AuthMcpScopes.RoleRead, async () =>
        {
            var (p, ps) = NormalizePaging(page, pageSize);
            var query = new RoleUsersQuery(roleId, p, ps);
            await eventBus.PublishAsync(query);

            return new McpPagedResult<McpRoleMemberDto>
            {
                Total = query.Result.Total,
                Page = p,
                PageSize = ps,
                Items = query.Result.Items.Adapt<List<McpRoleMemberDto>>()
            };
        });
    }

    static (int Page, int PageSize) NormalizePaging(int page, int pageSize) =>
        (Math.Max(1, page), Math.Clamp(pageSize, 1, 50));

    // UsersQuery / RoleUsersQuery 的 Handler 已脱敏；UserDetailQuery / FindUserByAccountQuery 未脱敏，在此统一显式脱敏并只挑安全字段。
    static McpUserProfileDto MapProfile(UserDetailDto user) => new()
    {
        Id = user.Id,
        Account = DataMaskingHelper.MaskAccount(user.Account) ?? user.Account,
        Name = user.Name,
        DisplayName = user.DisplayName,
        Enabled = user.Enabled,
        PhoneNumber = DataMaskingHelper.MaskPhoneNumber(user.PhoneNumber),
        Email = DataMaskingHelper.MaskEmail(user.Email),
        CompanyName = user.CompanyName,
        Department = user.Department,
        Position = user.Position,
        StaffId = user.StaffId,
        StaffDisplayName = user.StaffDisplayName,
        CurrentTeamId = user.CurrentTeamId,
        CreationTime = user.CreationTime,
        ModificationTime = user.ModificationTime
    };
}
