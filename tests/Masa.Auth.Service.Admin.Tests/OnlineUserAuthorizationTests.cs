// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using System.Text.RegularExpressions;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Service.Admin.Infrastructure.Attributes;
using Masa.Auth.Service.Admin.Infrastructure.Authorization;
using Masa.Auth.Service.Admin.Infrastructure.Extensions;
using Masa.Auth.Service.Admin.Infrastructure.Seeding;
using Masa.Auth.Service.Admin.Services;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Masa.Contrib.StackSdks.Config;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 在线用户接口的鉴权约束。鉴权不在处理方法里做，而是靠方法上的特性（进入 endpoint 元数据后由框架执行），
/// 所以"特性还在"和"路径推导出的权限码仍与种子权限对得上"都是需要固定住的约束——
/// 任何一个被无意改掉，接口会静默变成"匿名可访问"或"所有人（含 admin）都 403"，没有编译期或运行期的提示。
/// 种子权限怎么写入库（首次播种、存量库补齐）见 <c>PermissionSeederTests</c>。
/// </summary>
public class OnlineUserAuthorizationTests
{
    static MethodInfo Endpoint(string name) =>
        typeof(OnlineUserService).GetMethod(name, BindingFlags.Instance | BindingFlags.Public)
        ?? throw new InvalidOperationException($"endpoint method {name} not found");

    [Fact]
    public void KickUserAsync_RequiresPermissionCode_ViaMasaAuthorize_WithoutExplicitCode()
    {
        var attribute = Assert.Single(Endpoint(nameof(OnlineUserService.KickUserAsync)).GetCustomAttributes<MasaAuthorizeAttribute>());

        // 不写 Code：由 CodeAuthorizationMiddlewareResultHandler 按请求路径推导（与 TeamService.CreateAsync 一致）。
        // 显式 Code 不会被加 {appId}. 前缀，而用户的权限码带前缀，写了会永远匹配不上
        Assert.Equal(string.Empty, attribute.Code);
        // 也不能按角色放行：Roles 会绕过权限码校验
        Assert.True(string.IsNullOrEmpty(attribute.Roles));
        Assert.Empty(Endpoint(nameof(OnlineUserService.KickUserAsync)).GetCustomAttributes<AllowAnonymousAttribute>());
    }

    [Theory]
    [InlineData(nameof(OnlineUserService.GetListAsync))]
    [InlineData(nameof(OnlineUserService.GetSessionsAsync))]
    public void QueryEndpoints_RequireTheViewPermission_ViaExplicitMasaAuthorizeCode(string methodName)
    {
        // Masa 的 RouteHandlerBuilder 在 DisableAutoMapRoute 下不会应用到显式 MapGet，
        // 所以必须靠方法上的特性才有登录 + 权限校验。会话明细含设备与登录 IP（个人信息），只登录不够：
        // 两个读端点共用显式 Code api.online-user.view（授权处理器补 {appId}. 前缀后与种子行匹配）
        var method = Endpoint(methodName);
        var attribute = Assert.Single(method.GetCustomAttributes<MasaAuthorizeAttribute>());
        Assert.Equal(ElementPermissionCodes.ApiOnlineUserView, attribute.Code);
        Assert.True(string.IsNullOrEmpty(attribute.Roles));
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>());
    }

    [Theory]
    // 显式 Code：补 {appId}. 前缀（此前原样比较永远匹配不上）
    [InlineData("api.online-user.view", "auth-service-id", "/api/online-user", "auth-service-id.api.online-user.view")]
    // 已经带了前缀：不重复补
    [InlineData("auth-service-id.api.online-user.view", "auth-service-id", "/api/online-user", "auth-service-id.api.online-user.view")]
    // 没写 Code（踢人端点）：按请求路径推导
    [InlineData("", "auth-service-id", "/api/online-user/kick", "auth-service-id.api.online-user.kick")]
    [InlineData(null, "auth-service-id", "/api/online-user/kick", "auth-service-id.api.online-user.kick")]
    public void RequestCode_Resolution_PrefixesExplicitCodes_AndDerivesFromThePathOtherwise(
        string? explicitCode, string appId, string path, string expected)
        => Assert.Equal(expected, MasaAuthorizeCode.Resolve(explicitCode, appId, path));

    [Fact]
    public void ViewPermissionCode_IsGrantedByTheSeededViewApi_ButNotByTheKickApi_AndViceVersa()
    {
        const string serviceId = "auth-service-id";
        // 处理器实际校验的查看请求码 = {appId}. + 端点显式 Code
        var viewRequestCode = MasaAuthorizeCode.Resolve(
            ElementPermissionCodes.ApiOnlineUserView, serviceId, $"/{OnlineUserService.BaseRoute}");
        var kickRequestCode = MasaAuthorizeCode.Resolve(
            null, serviceId, $"/{OnlineUserService.BaseRoute}/{OnlineUserService.KickRoute}");

        var auth = PermissionCatalog.Build(project => $"{project.Name}-web-id", _ => serviceId)
            .Single(system => system.SystemId == MasaStackProject.Auth.Name);
        string SeededCode(string code) => auth.Walk().Select(node => node.Spec)
            .Single(spec => spec.Type == PermissionTypes.Api && spec.Code == code)
            .ToPermission(MasaStackProject.Auth.Name).ReplenishCode;

        var viewAllowCodes = new[] { SeededCode(ElementPermissionCodes.ApiOnlineUserView) };
        var kickAllowCodes = new[] { SeededCode(ElementPermissionCodes.ApiOnlineUserKick) };

        // 查看与踢人分开授予：只有查看权限调不了踢人，只有踢人权限读不到列表 / 会话明细
        Assert.True(viewAllowCodes.WildCardContains(viewRequestCode));
        Assert.False(viewAllowCodes.WildCardContains(kickRequestCode));
        Assert.True(kickAllowCodes.WildCardContains(kickRequestCode));
        Assert.False(kickAllowCodes.WildCardContains(viewRequestCode));
    }

    [Fact]
    public void KickPermissionCode_MatchesTheCodeDerivedFromTheRoute()
    {
        // 复刻 CodeAuthorizationMiddlewareResultHandler 的默认规则（路径 → 小写、分隔符转 '.'；{appId}. 前缀由下面的 ReplenishCode 提供）
        var path = $"/{OnlineUserService.BaseRoute}/{OnlineUserService.KickRoute}";
        var derived = Regex.Replace(Regex.Replace(path, @"\\", "."), "/", ".").Trim('.').ToLower();

        Assert.Equal(ElementPermissionCodes.ApiOnlineUserKick, derived);
    }

    [Fact]
    public void SeededKickPermission_IsMatchedByTheRequestCode_ThroughTheRealMatcher()
    {
        const string serviceId = "auth-service-id";
        var path = $"/{OnlineUserService.BaseRoute}/{OnlineUserService.KickRoute}";
        var requestCode = $"{serviceId}." + Regex.Replace(Regex.Replace(path, @"\\", "."), "/", ".").Trim('.').ToLower();

        // 种子里真实的踢人 Api 声明（目录里 Api 的 AppId 就是服务应用 Id），而不是在这里手写一份
        var kickApi = PermissionCatalog.Build(project => $"{project.Name}-web-id", _ => serviceId)
            .Single(system => system.SystemId == MasaStackProject.Auth.Name)
            .Walk().Select(node => node.Spec)
            .Single(spec => spec.Type == PermissionTypes.Api && spec.Code == ElementPermissionCodes.ApiOnlineUserKick);
        var seeded = kickApi.ToPermission(MasaStackProject.Auth.Name);

        // 用户的 API 权限码列表 = 其拥有的 Api 权限的 ReplenishCode（见 QueryHandler.GetUserApiPermissionCodeQueryAsync）
        var userAllowCodes = new[] { seeded.ReplenishCode };

        Assert.True(userAllowCodes.WildCardContains(requestCode));
        // 没有踢人权限的用户（只有别的权限码）不能放行
        Assert.False(new[] { $"{serviceId}.api.team.create" }.WildCardContains(requestCode));
        Assert.False(Array.Empty<string>().WildCardContains(requestCode));
    }
}
