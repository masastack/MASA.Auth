// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Infrastructure;

/// <summary>
/// 启动时的内置数据：权限、组织（部门、admin、system 用户、默认团队）、SSO 客户端。只做编排，每一步都是幂等的。
/// 权限的定义在 <see cref="PermissionCatalog"/>，怎么收敛到库里见 <see cref="PermissionSeeder"/>。
/// </summary>
public class AuthSeedData
{
    const string SystemAccount = "system";

    public async Task SeedAsync(WebApplicationBuilder builder)
    {
        var serviceProvider = builder.Services.BuildServiceProvider();
        //use event bus publish seed data will cache
        var eventBus = serviceProvider.GetRequiredService<IEventBus>();
        var context = serviceProvider.GetRequiredService<AuthDbContext>();
        var masaStackConfig = serviceProvider.GetRequiredService<IMasaStackConfig>();
        var _multiEnvironmentSetter = serviceProvider.GetRequiredService<IMultiEnvironmentSetter>();
        var seedLogger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<AuthSeedData>();

        _multiEnvironmentSetter.SetEnvironment(masaStackConfig.Environment);

        var userSetter = serviceProvider.GetService<IUserSetter>();
        var auditUser = new IdentityUser() { Id = masaStackConfig.GetDefaultUserId().ToString(), UserName = SystemAccount };
        // using 声明等价于 try/finally：哪一步抛异常，审计用户也会被还原
        using var userSetterHandle = userSetter!.Change(auditUser);

        // 顺序沿用原来的：权限 → 组织 → SSO 客户端
        await SeedPermissionsAsync(context, masaStackConfig, seedLogger);
        await SeedOrganizationAsync(eventBus, context, masaStackConfig);
        await SeedSsoClientsAsync(builder, eventBus, context, masaStackConfig);

        #region all permission cache
        // 必须在所有步骤之后：权限缓存按库整体重建。UserAuthorizedDomainEventHandler 在缓存里按 AppId + Code 找权限行，
        // 缓存里没有刚补进库的行，会被 fail-closed 吞成"无权限"（内置 admin 也一样）
        await eventBus.PublishAsync(new SyncPermissionRedisCommand());
        #endregion
    }

    /// <summary>
    /// 首次部署写入全部内置权限；已初始化的库只补代码依赖的行（接口权限、授予它们的 Element、随版本新增的页面），
    /// 管理员改过、删过的菜单不动。目录与规则见 <see cref="PermissionCatalog"/> / <see cref="PermissionSeeder"/>。
    /// </summary>
    static async Task SeedPermissionsAsync(AuthDbContext context, IMasaStackConfig masaStackConfig, ILogger? logger)
    {
        var catalog = PermissionCatalog.Build(
            project => masaStackConfig.GetWebId(project),
            project => masaStackConfig.GetServiceId(project));
        await PermissionSeeder.EnsureAsync(context, catalog, logger);
    }

    static async Task SeedOrganizationAsync(IEventBus eventBus, AuthDbContext context, IMasaStackConfig masaStackConfig)
    {
        var departmentId = Guid.Empty;
        var adminStaffId = Guid.Empty;
        string system = SystemAccount, admin = WellKnownAccounts.Admin;

        if (!context.Set<Department>().Any())
        {
            var dapertmentCommand = new UpsertDepartmentCommand(new UpsertDepartmentDto
            {
                Name = MasaStackConsts.ORGANIZATION_NAME,
                Description = MasaStackConsts.ORGANIZATION_DESCRIPTION,
                Enabled = true
            });
            await eventBus.PublishAsync(dapertmentCommand);
            departmentId = dapertmentCommand.Result;
        }

        if (!context.Set<User>().Any(UserUniqueKeyQueries.AccountEquals(context, admin)))
        {
            var addStaffDto = new AddStaffDto
            {
                Name = admin,
                Account = admin,
                JobNumber = "9527",
                StaffType = StaffTypes.Internal,
                Gender = GenderTypes.Male,
                Password = masaStackConfig.AdminPwd,
                DisplayName = "Administrator",
                Avatar = "https://cdn.masastack.com/stack/images/avatar/mr.gu.svg",
                Email = "admin@masastack.com",
                CompanyName = "ShuShan",
                PhoneNumber = "15888888888",
                Enabled = true
            };
            if (departmentId != Guid.Empty)
            {
                addStaffDto.DepartmentId = departmentId;
            }
            var addStaffCommand = new AddStaffCommand(addStaffDto);
            await eventBus.PublishAsync(addStaffCommand);
            adminStaffId = addStaffCommand!.Result?.Id ?? Guid.Empty;
        }

        if (!context.Set<User>().Any(UserUniqueKeyQueries.AccountEquals(context, system)))
        {
            await eventBus.PublishAsync(new AddUserCommand(new AddUserDto
            {
                Id = masaStackConfig.GetDefaultUserId(),
                Account = system,
                Name = system,
                DisplayName = "System",
                Avatar = "https://cdn.masastack.com/stack/images/avatar/mr.zhen.svg",
                Email = "system@masastack.com",
                Enabled = true
            }));
        }

        if (!context.Set<Team>().Any())
        {
            var addTeamDto = new AddTeamDto
            {
                Id = masaStackConfig.GetDefaultTeamId(),
                Type = TeamTypes.Ordinary,
                Name = MasaStackConsts.MASA_STACK_TEAM,
                Avatar = new AvatarValueDto
                {
                    Name = MasaStackConsts.MASA_STACK_TEAM,
                    Color = "blue"
                }
            };
            if (adminStaffId != Guid.Empty)
            {
                addTeamDto.AdminStaffs.Add(adminStaffId);
            }
            await eventBus.PublishAsync(new AddTeamCommand(addTeamDto));
        }
    }

    static async Task SeedSsoClientsAsync(
        WebApplicationBuilder builder,
        IEventBus eventBus,
        AuthDbContext context,
        IMasaStackConfig masaStackConfig)
    {
        var uiDomainPairs = masaStackConfig.GetUIDomainPairs();
        var clientDefaultLogoUrl = "https://cdn.masastack.com/stack/auth/ico/auth-client-default.svg";
        foreach (var uiDomainPair in uiDomainPairs)
        {
            if (context.Set<Client>().Any(u => u.ClientId == uiDomainPair.Key))
            {
                continue;
            }

            var clientDto = new AddClientDto
            {
                ClientId = uiDomainPair.Key,
                ClientName = uiDomainPair.Key,
                ClientUri = "",
                RequireConsent = false,
                AllowedScopes = new List<string> { "openid", "profile" },
                RedirectUris = new List<string> { $"{uiDomainPair.Value}/signin-oidc" },
                PostLogoutRedirectUris = new List<string> { $"{uiDomainPair.Value}/signout-callback-oidc" },
                // 不再播种 FrontChannelLogoutUri / BackChannelLogoutUri：
                // 它们过去指向 {ui}/account/frontchannellogout 与 {ui}/account/backchannellogout，
                // 但这些前端是 nginx 托管的 WASM 静态站点，没有任何服务端路由能接收，
                // 填了只会让 IS4 去 POST 一个不存在的地址（并在登出页渲染一个 404 的 iframe），还会误导排查。
                // "被踢即下线"走 SSO 的 /session/status 探测心跳（见 docs/sso-online-user-kick.md），不依赖客户端登记登出地址。
                LogoUri = clientDefaultLogoUrl
            };

            if (masaStackConfig.GetWebId(MasaStackProject.Auth) == uiDomainPair.Key && builder.Environment.IsDevelopment())
            {
                var urls = builder.Build().Urls;//TODO:this point, it is empty
                clientDto.RedirectUris.AddRange(urls.Select(url => $"{url}/signin-oidc"));
                clientDto.PostLogoutRedirectUris.AddRange(urls.Select(url => $"{url}/signout-callback-oidc"));
            }

            await eventBus.PublishAsync(new AddClientCommand(clientDto));

            //add custom register
            await eventBus.PublishAsync(new AddCustomLoginCommand(new AddCustomLoginDto
            {
                ClientId = uiDomainPair.Key,
                Enabled = true,
                Name = uiDomainPair.Key,
                Title = uiDomainPair.Key,
                RegisterFields = new List<RegisterFieldDto>
                {
                    new RegisterFieldDto(RegisterFieldTypes.PhoneNumber,1,true),
                    new RegisterFieldDto(RegisterFieldTypes.DisplayName,2,false)
                }
            }));
        }
    }
}
