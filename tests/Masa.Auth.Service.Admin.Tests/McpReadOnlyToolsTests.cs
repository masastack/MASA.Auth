// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Masa.Auth.Contracts.Admin;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Infrastructure.Dtos;
using Masa.Auth.Contracts.Admin.Permissions;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Domain.Subjects.Aggregates;
using Masa.Auth.EntityFrameworkCore.Repositories;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;
using Masa.Auth.Service.Admin.Application.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Masa.Auth.Service.Admin.Infrastructure;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Mcp;
using Masa.Auth.Service.Admin.Mcp.Models;
using Masa.Auth.Service.Admin.Mcp.Tools;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

public class McpReadOnlyToolsTests
{
    static readonly string[] ExpectedToolNames =
    {
        "search_users", "get_user_profile", "get_user_roles",
        "search_roles", "get_role_detail", "get_role_users",
        "check_user_permission", "get_user_app_permissions", "get_user_menus"
    };

    static HttpContextAccessor AccessorOf(ClaimsPrincipal user) =>
        new() { HttpContext = new DefaultHttpContext { User = user } };

    static ClaimsPrincipal PrincipalOf(params string[] scopes)
    {
        var identity = new ClaimsIdentity("test");
        if (scopes.Length > 0)
        {
            // 调用方按多个 claim 或单 claim 空格分隔都可模拟
            foreach (var s in scopes)
            {
                identity.AddClaim(new Claim("scope", s));
            }
        }
        return new ClaimsPrincipal(identity);
    }

    static ClaimsPrincipal AllScopePrincipal() => PrincipalOf(AuthMcpScopes.UserRead, AuthMcpScopes.RoleRead, AuthMcpScopes.PermissionRead);

    static IEventBus EventBusStub(Action<object?>? onPublish = null, Action? countPublish = null) =>
        StubProxy.Create<IEventBus>((method, args) =>
        {
            if (method.Name == "PublishAsync" && args is { Length: > 0 })
            {
                countPublish?.Invoke();
                onPublish?.Invoke(args[0]);
                return (true, Task.CompletedTask);
            }
            return (false, null);
        });

    // ---------- 工具清单与 ReadOnly 声明锚定 ----------

    [Fact]
    public void Tools_ExposeExactlyTheNineReadOnlyP0Tools()
    {
        var classes = new[] { typeof(UserAndRoleQueryTools), typeof(PermissionDiagnosisTools) };
        foreach (var type in classes)
        {
            Assert.NotEmpty(type.GetCustomAttributes(typeof(McpServerToolTypeAttribute), false));
        }

        var methods = classes.SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes(typeof(McpServerToolAttribute), false).Length > 0)
            .ToList();

        Assert.Equal(9, methods.Count);
        var names = methods.Select(m => ((McpServerToolAttribute)m.GetCustomAttributes(typeof(McpServerToolAttribute), false).Single()).Name).ToList();
        Assert.Equal(ExpectedToolNames.OrderBy(x => x), names.OrderBy(x => x));

        foreach (var method in methods)
        {
            var attr = (McpServerToolAttribute)method.GetCustomAttributes(typeof(McpServerToolAttribute), false).Single();
            Assert.True(attr.ReadOnly == true);
            Assert.False(string.IsNullOrWhiteSpace(method.GetCustomAttributes(typeof(DescriptionAttribute), false).Cast<DescriptionAttribute>().FirstOrDefault()?.Description));
        }
    }

    // ---------- 投影与脱敏 ----------

    static McpReadOnlyToolsTests() => MapsterAdapterConfig.TypeAdapter();

    [Fact]
    public async Task GetUserProfile_StripsPasswordIdCardAddress_AndMasksPii()
    {
        var dto = new UserDetailDto
        {
            Id = Guid.NewGuid(),
            Account = "zhangsan",
            Name = "张三",
            DisplayName = "张三",
            Enabled = true,
            PhoneNumber = "13812345678",
            Email = "zhangsan@example.com",
            Password = "md5-password-hash",
            IdCard = "110101199001011234",
            Landline = "010-88888888",
            Department = "研发部",
            Position = "工程师"
        };
        dto.Address = new AddressValueDto();
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is UserDetailQuery q) q.Result = dto;
        });
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        var profile = await tools.GetUserProfileAsync(userId: dto.Id);
        var json = JsonSerializer.Serialize(profile);

        Assert.DoesNotContain("Password", json);
        Assert.DoesNotContain("md5-password-hash", json);
        Assert.DoesNotContain("IdCard", json);
        Assert.DoesNotContain("110101199001011234", json);
        Assert.DoesNotContain("Address", json);
        Assert.DoesNotContain("Landline", json);

        Assert.DoesNotContain("13812345678", profile.PhoneNumber);
        Assert.Equal("138****5678", profile.PhoneNumber);
        Assert.DoesNotContain("zhangsan@example.com", profile.Email);
        Assert.DoesNotContain("zhangsan", profile.Account);
        Assert.Equal("研发部", profile.Department);
    }

    [Fact]
    public async Task SearchUsers_DoesNotDoubleMaskAlreadyMaskedUsers()
    {
        var user = new UserDto
        {
            Id = Guid.NewGuid(),
            Account = "zhang**",
            PhoneNumber = "138****5678",
            Email = "zh**@example.com",
            DisplayName = "张三",
            Enabled = true
        };
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is UsersQuery q) q.Result = new PaginationDto<UserDto>(1, new List<UserDto> { user });
        });
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        var result = await tools.SearchUsersAsync();
        var summary = Assert.Single(result.Items);
        Assert.Equal("zhang**", summary.Account);
        Assert.Equal("138****5678", summary.PhoneNumber);
        Assert.Equal("zh**@example.com", summary.Email);
    }

    [Fact]
    public async Task GetRoleDetail_OmitsEmbeddedPlaintextUsers()
    {
        var role = new RoleDetailDto
        {
            Id = Guid.NewGuid(),
            Name = "管理员",
            Code = "admin",
            Enabled = true,
            Type = default,
            Users = new List<UserSelectDto>
            {
                new() { Id = Guid.NewGuid(), Name = "张三", DisplayName = "张三", Account = "zhangsan", PhoneNumber = "13812345678", Email = "zhangsan@example.com" }
            },
            Permissions = new List<SubjectPermissionRelationDto> { new(Guid.NewGuid(), true) },
            ParentRoles = new List<Guid> { Guid.NewGuid() },
            ChildrenRoles = new List<Guid>(),
            Teams = new List<Guid>(),
            Clients = new List<string> { "app1" }
        };
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is RoleDetailQuery q) q.Result = role;
        });
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        var detail = await tools.GetRoleDetailAsync(roleId: role.Id);
        var json = JsonSerializer.Serialize(detail);

        Assert.DoesNotContain("Users", json);
        Assert.DoesNotContain("13812345678", json);
        Assert.DoesNotContain("zhangsan@example.com", json);
        Assert.Single(detail.Permissions);
        Assert.Equal(role.Type.ToString(), detail.Type);
        Assert.Equal(role.ParentRoles, detail.ParentRoleIds);
    }

    [Fact]
    public async Task GetUserMenus_ProjectsOnlyCompactFields()
    {
        var id = Guid.NewGuid();
        var menu = new List<Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model.MenuModel>
        {
            new()
            {
                Id = id, Name = "用户管理", Code = "user", Url = "/user", Icon = "icon",
                MatchPattern = "/user/*", Legend = "legend",
                Children = new List<Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model.MenuModel>
                {
                    new() { Id = Guid.NewGuid(), Name = "子菜单", Code = "sub", Url = "/user/sub", Children = new() }
                }
            }
        };
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is AppMenuListQuery q) q.Result = menu;
        });
        var tools = new PermissionDiagnosisTools(bus, AccessorOf(AllScopePrincipal()));

        var result = await tools.GetUserMenusAsync(Guid.NewGuid(), "app1");
        Assert.Single(result);
        Assert.Equal("/user", result[0].Url);
        Assert.Single(result[0].Children);
    }

    // ---------- 分页与参数校验 ----------

    [Theory]
    [InlineData(1, 20, 1, 20)]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-5, 500, 1, 50)]
    [InlineData(3, 51, 3, 50)]
    public async Task RoleUsersQuery_Paging_ClampsBounds(int page, int size, int expectedPage, int expectedSize)
    {
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is RoleUsersQuery q) q.Result = new PaginationDto<Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model.UserSelectModel>(0, new());
        });
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        var result = await tools.GetRoleUsersAsync(Guid.NewGuid(), page, size);
        Assert.Equal(expectedPage, result.Page);
        Assert.Equal(expectedSize, result.PageSize);
    }

    [Fact]
    public async Task GetUserProfile_RequiresExactlyOneOfUserIdOrAccount_WithoutPublishingQuery()
    {
        var publishCount = 0;
        var bus = EventBusStub(countPublish: () => publishCount++);
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetUserProfileAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetUserProfileAsync(Guid.NewGuid(), "alice"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetUserProfileAsync(Guid.Empty, null));

        Assert.Equal(0, publishCount);
    }

    [Fact]
    public async Task GetRoleDetail_RequiresRoleIdOrCode_WithoutPublishingQuery()
    {
        var publishCount = 0;
        var bus = EventBusStub(countPublish: () => publishCount++);
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetRoleDetailAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetRoleDetailAsync(null, " "));

        Assert.Equal(0, publishCount);
    }

    // ---------- Scope 守卫 ----------

    [Fact]
    public void RequireScope_AcceptsSpaceSeparatedAndMultipleScopeClaims()
    {
        McpToolScope.RequireScope(PrincipalOf("openid profile mcp.auth.user.read"), AuthMcpScopes.UserRead);
        McpToolScope.RequireScope(PrincipalOf("openid", "mcp.auth.role.read"), AuthMcpScopes.RoleRead);
    }

    [Fact]
    public void RequireScope_RejectsMissingScopeOrUnauthenticatedUser()
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            McpToolScope.RequireScope(PrincipalOf("openid profile"), AuthMcpScopes.UserRead));
        Assert.Throws<UnauthorizedAccessException>(() =>
            McpToolScope.RequireScope(new ClaimsPrincipal(new ClaimsIdentity()), AuthMcpScopes.UserRead));
    }

    [Fact]
    public void ScopeCatalog_BuildsToolToScopeMappingFromAttributes()
    {
        var catalog = new McpToolScopeCatalog(new[] { typeof(UserAndRoleQueryTools).Assembly });
        foreach (var name in new[] { "search_users", "get_user_profile", "get_user_roles" })
            Assert.Equal(AuthMcpScopes.UserRead, catalog.ScopeForTool(name));
        foreach (var name in new[] { "search_roles", "get_role_detail", "get_role_users" })
            Assert.Equal(AuthMcpScopes.RoleRead, catalog.ScopeForTool(name));
        foreach (var name in new[] { "check_user_permission", "get_user_app_permissions", "get_user_menus" })
            Assert.Equal(AuthMcpScopes.PermissionRead, catalog.ScopeForTool(name));
        Assert.Null(catalog.ScopeForTool("unknown_tool"));
        Assert.Null(catalog.ScopeForTool(null));
        Assert.Equal(
            new[] { AuthMcpScopes.PermissionRead, AuthMcpScopes.RoleRead, AuthMcpScopes.UserRead },
            catalog.AllScopes);
    }

    [Fact]
    public async Task ToolEntryPoints_EnforceCategoryScope()
    {
        var roleOnly = AccessorOf(PrincipalOf(AuthMcpScopes.RoleRead));
        var userTools = new UserAndRoleQueryTools(EventBusStub(), roleOnly);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.SearchUsersAsync());

        var userOnly = AccessorOf(PrincipalOf(AuthMcpScopes.UserRead));
        var permTools = new PermissionDiagnosisTools(EventBusStub(), userOnly);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => permTools.GetUserMenusAsync(Guid.NewGuid(), "app"));
    }

    [Fact]
    public void ToolAuthorizationMiddleware_ExtractsOnlyToolsCallNames()
    {
        Assert.Equal(new[] { "search_users" }, McpToolAuthorizationMiddleware.ExtractToolNames("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"search_users\",\"arguments\":{}}}"));
        Assert.Empty(McpToolAuthorizationMiddleware.ExtractToolNames("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"));
        Assert.Empty(McpToolAuthorizationMiddleware.ExtractToolNames("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\"}"));
        Assert.Empty(McpToolAuthorizationMiddleware.ExtractToolNames("not json"));
        Assert.Equal(new[] { "search_users", "search_roles" }, McpToolAuthorizationMiddleware.ExtractToolNames(
            "[{\"method\":\"tools/call\",\"params\":{\"name\":\"search_users\"}},{\"method\":\"tools/list\"},{\"method\":\"tools/call\",\"params\":{\"name\":\"search_roles\"}}]"));
    }

    [Fact]
    public void AuthorizationResponses_BuildInsufficientScopeChallengeWithResourceMetadata()
    {
        const string prm = "https://biz.example.com/.well-known/oauth-protected-resource";
        var header = McpAuthResponses.BuildInsufficientScopeHeader(prm, new[] { AuthMcpScopes.RoleRead });
        Assert.Contains("error=\"insufficient_scope\"", header);
        Assert.Contains("scope=\"mcp.auth.role.read\"", header);
        Assert.Contains($"resource_metadata=\"{prm}\"", header);

        // 端点级 403（不传 scopes）不带 scope 参数，避免把“任一 scope 即可”误述为全部必需
        var endpointHeader = McpAuthResponses.BuildInsufficientScopeHeader(prm);
        Assert.Contains("error=\"insufficient_scope\"", endpointHeader);
        Assert.Contains($"resource_metadata=\"{prm}\"", endpointHeader);
        Assert.DoesNotContain("scope=\"", endpointHeader);
    }

    [Fact]
    public void AuthorizationResponses_BuildResourceMetadataUri_IncludesSchemeHostAndPathBase()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("auth.example.com", 18102);
        ctx.Request.PathBase = new PathString("/admin");
        Assert.Equal("https://auth.example.com:18102/admin/.well-known/oauth-protected-resource",
            McpAuthResponses.BuildResourceMetadataUri(ctx.Request));

        ctx.Request.PathBase = PathString.Empty;
        Assert.Equal("https://auth.example.com:18102/.well-known/oauth-protected-resource",
            McpAuthResponses.BuildResourceMetadataUri(ctx.Request));
    }

    [Fact]
    public async Task AllToolEntryPoints_RejectCallerWithoutReadScope()
    {
        var accessor = AccessorOf(PrincipalOf("openid"));
        var userTools = new UserAndRoleQueryTools(EventBusStub(), accessor);
        var permTools = new PermissionDiagnosisTools(EventBusStub(), accessor);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.SearchUsersAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.GetUserProfileAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.GetUserRolesAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.SearchRolesAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.GetRoleDetailAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => userTools.GetRoleUsersAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => permTools.CheckUserPermissionAsync(Guid.NewGuid(), "app", "code"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => permTools.GetUserAppPermissionsAsync(Guid.NewGuid(), "app"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => permTools.GetUserMenusAsync(Guid.NewGuid(), "app"));
    }

    // ---------- 业务异常转换 ----------

    [Fact]
    public async Task CheckUserPermission_WhenPermissionCodeMissing_ReturnsStructuredResultWithoutThrowing()
    {
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is AppPermissionAuthorizedQuery)
            {
                throw new UserFriendlyException(errorCode: UserFriendlyExceptionCodes.PERMISSION_APP_ID_CODE_NOT_FOUND);
            }
        });
        var tools = new PermissionDiagnosisTools(bus, AccessorOf(AllScopePrincipal()));

        var result = await tools.CheckUserPermissionAsync(Guid.NewGuid(), "biz-app", "nonexistent.code");
        Assert.False(result.Authorized);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task SearchUsers_UsesClampedPaging_AndPublishesUsersQuery()
    {
        UsersQuery? captured = null;
        var bus = EventBusStub(onPublish: evt =>
        {
            if (evt is UsersQuery q)
            {
                captured = q;
                q.Result = new PaginationDto<UserDto>(0, new List<UserDto>());
            }
        });
        var tools = new UserAndRoleQueryTools(bus, AccessorOf(AllScopePrincipal()));

        var result = await tools.SearchUsersAsync(search: "alice", page: 0, pageSize: 999);

        Assert.NotNull(captured);
        Assert.Equal("alice", captured!.Search);
        Assert.Equal(1, captured.Page);
        Assert.Equal(50, captured.PageSize);
        Assert.Equal(1, result.Page);
        Assert.Equal(50, result.PageSize);
    }

    // ---------- UsersQuery Search 关键字过滤（真实 Handler + 真实仓储 + SQLite） ----------

    [Fact]
    public async Task UsersQuery_Search_FiltersByAccountNameOrDisplayName()
    {
        using var db = new SqliteAuthDb();
        var ctx = db.Context;

        ctx.Set<User>().Add(new User("张三", "ZhangSan", null, "alice01", null, "公司A", "alice@example.com", "13811112222"));
        ctx.Set<User>().Add(new User("李四", "LiSi", null, "bob02", null, "公司B", "bob@example.com", "13933334444"));
        ctx.Set<User>().Add(new User("张三丰", "ZhangSanFeng", null, "carol03", null, "公司C", "carol@example.com", "13755556666"));
        await ctx.SaveChangesAsync();

        var uow = StubProxy.Create<Masa.BuildingBlocks.Data.UoW.IUnitOfWork>((method, _) =>
        {
            if (method.Name.StartsWith("get_", StringComparison.Ordinal)
                && method.ReturnType != typeof(object)
                && method.ReturnType.IsAssignableFrom(typeof(Masa.Auth.EntityFrameworkCore.AuthDbContext)))
            {
                return (true, ctx);
            }
            return (false, null);
        });

        var handler = new UserQueryHandler(
            new UserRepository(ctx, uow), ctx, null!, null!, null!, null!, null!, null!);

        var byName = new UsersQuery(1, 10, Guid.Empty, null, null, null, "张三");
        await handler.GetUsersAsync(byName);
        Assert.Equal(2, byName.Result.Total);
        Assert.All(byName.Result.Items, u => Assert.Equal("张", u.Name!.Substring(0, 1)));

        var byAccount = new UsersQuery(1, 10, Guid.Empty, null, null, null, "alice01");
        await handler.GetUsersAsync(byAccount);
        Assert.Equal(1, byAccount.Result.Total);
        Assert.Equal("138****2222", byAccount.Result.Items[0].PhoneNumber);

        var byDisplayName = new UsersQuery(1, 10, Guid.Empty, null, null, null, "ZhangSanFeng");
        await handler.GetUsersAsync(byDisplayName);
        Assert.Equal(1, byDisplayName.Result.Total);

        var noSearch = new UsersQuery(1, 10, Guid.Empty, null, null, null);
        await handler.GetUsersAsync(noSearch);
        Assert.Equal(3, noSearch.Result.Total);
    }
}
