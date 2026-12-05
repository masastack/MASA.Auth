// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Application.Projects;

public class QueryHandler
{
    private readonly IPmClient _pmClient;
    private readonly IDccClient _dccClient;
    private readonly IPermissionRepository _permissionRepository;
    private readonly UserDomainService _userDomainService;
    private readonly IMultiEnvironmentUserContext _multiEnvironmentUserContext;
    private readonly ILogger<QueryHandler> _logger;
    private readonly IWebHostEnvironment _webHostEnvironment;
    private readonly IGlobalNavVisibleRepository _globalNavVisibleRepository;

    public QueryHandler(
        IPmClient pmClient,
        IPermissionRepository permissionRepository,
        UserDomainService userDomainService,
        IDccClient dccClient,
        IMultiEnvironmentUserContext multiEnvironmentUserContext,
        ILogger<QueryHandler> logger,
        IWebHostEnvironment webHostEnvironment,
        IGlobalNavVisibleRepository globalNavVisibleRepository)
    {
        _pmClient = pmClient;
        _permissionRepository = permissionRepository;
        _userDomainService = userDomainService;
        _dccClient = dccClient;
        _multiEnvironmentUserContext = multiEnvironmentUserContext;
        _logger = logger;
        _webHostEnvironment = webHostEnvironment;
        _globalNavVisibleRepository = globalNavVisibleRepository;
    }

    [EventHandler]
    public async Task GetProjectListAsync(ProjectListQuery query)
    {
        query.Result = await GetProjectDtoListAsync(_multiEnvironmentUserContext.Environment, AppTypes.UI, AppTypes.Service);
    }

    [EventHandler]
    public async Task GetProjectUIAppListAsync(ProjectUIAppListQuery query)
    {
        query.Result = await GetProjectDtoListAsync(_multiEnvironmentUserContext.Environment, AppTypes.UI);

        // 指定 clientId 时，按应用的全局导航可见性配置（GlobalNavVisible）过滤不可见的应用
        if (!string.IsNullOrEmpty(query.ClientId))
        {
            var appIds = query.Result.SelectMany(p => p.Apps).Select(a => a.Identity).Distinct().ToList();
            var hideAppIds = await GetHiddenAppIdsAsync(appIds, query.ClientId);
            if (hideAppIds.Count > 0)
            {
                query.Result.ForEach(p => p.Apps.RemoveAll(a => hideAppIds.Contains(a.Identity)));
                query.Result.RemoveAll(p => p.Apps.Count == 0);
            }
        }

        var menuPermissions = await _permissionRepository.GetListAsync(p => p.Enabled && (p.Type == PermissionTypes.Menu
                || p.Type == PermissionTypes.Element));
        query.Result.SelectMany(p => p.Apps).ToList().ForEach(a =>
        {
            a.Navs = menuPermissions.Where(p => p.AppId == a.Identity && p.GetParentId() == Guid.Empty)
            .OrderBy(p => p.Order).Select(p => new PermissionNavDto
            {
                Id = p.Id,
                Name = p.Name,
                Code = p.Code,
                Icon = p.Icon,
                PermissionType = p.Type,
                Children = GetChildren(p.Id, menuPermissions)
            }).ToList();
        });
    }

    [EventHandler]
    public async Task NavigationListQueryAsync(NavigationListQuery query)
    {
        query.Result = await GetProjectDtoListAsync(_multiEnvironmentUserContext.Environment, AppTypes.UI);
        var permissionIds = await _userDomainService.GetPermissionIdsAsync(query.UserId);
        var menuPermissions = (await _permissionRepository.GetListAsync(p => p.Type == PermissionTypes.Menu
                            && permissionIds.Contains(p.Id) && p.Enabled)).ToList();

        await RemoveInvisibleMenu(query.ClientId, menuPermissions);
        FillAppNavs(query.Result, menuPermissions, true);
    }

    [EventHandler]
    public async Task GetProjectListByAppIdsAsync(ProjectListByAppIdsQuery query)
    {
        if (query.AppIds.Count == 0)
        {
            query.Result = new();
            return;
        }

        query.Result = await GetProjectDtoListByAppIdsAsync(
            _multiEnvironmentUserContext.Environment,
            query.AppIds,
            AppTypes.UI);

        var menuPermissions = (await _permissionRepository.GetListAsync(p =>
                p.Type == PermissionTypes.Menu &&
                p.Enabled &&
                query.AppIds.Contains(p.AppId)))
            .ToList();

        FillAppNavs(query.Result, menuPermissions, true);
    }

    private void FillAppNavs(List<ProjectDto> projects, List<Permission> menuPermissions, bool removeEmptyProject)
    {
        projects.SelectMany(p => p.Apps).ToList().ForEach(a =>
        {
            a.Navs = menuPermissions
                .Where(p => p.AppId == a.Identity)
                .Where(p => p.GetParentId() == Guid.Empty)
                .OrderBy(p => p.Order)
                .Select(p => new PermissionNavDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    Icon = p.Icon,
                    Url = $"{a.Url?.EnsureTrailingSlash()}{p.Url?.TrimStart('/')}",
                    Code = p.Code,
                    PermissionType = p.Type,
                    Children = GetChildren(p.Id, menuPermissions, a.Url ?? "")
                }).ToList();
        });

        if (removeEmptyProject)
        {
            projects.RemoveAll(r => r.Apps.All(a => a.Navs.Count == 0));
        }
    }

    private async Task<List<ProjectDto>> GetProjectDtoListAsync(string? env, params AppTypes[] appTypes)
    {
        if (env.IsNullOrEmpty())
        {
            env = _webHostEnvironment.EnvironmentName;
            _logger.LogWarning($"User context environment is empty,use system environment {env}");
        }

        var result = new List<ProjectDto>();
        var projects = await _pmClient.ProjectService.GetProjectAppsAsync(env);
        var tags = await _dccClient.LabelService.GetListByTypeCodeAsync("ProjectType");
        if (projects.Any())
        {
            result = projects.Select(p => new ProjectDto
            {
                Name = p.Name,
                Id = p.Id,
                Identity = p.Identity,
                Apps = p.Apps.Where(a => appTypes.Contains(a.Type))
                    .DistinctBy(a => a.Identity).Select(a => new AppDto
                    {
                        Name = a.Name,
                        Id = a.Id,
                        Tag = tags.FirstOrDefault(tag => tag.Code == p.LabelCode)?.Name ?? "Uncategorized",
                        Identity = a.Identity,
                        ProjectId = a.ProjectId,
                        Url = a.Url,
                        Type = a.Type
                    }).ToList()
            }).ToList();
        }
        return result;
    }

    private async Task<List<ProjectDto>> GetProjectDtoListByAppIdsAsync(
        string? env,
        IEnumerable<string> appIds,
        params AppTypes[] appTypes)
    {
        var appIdSet = appIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (appIdSet.Count == 0)
        {
            return new();
        }

        var result = await GetProjectDtoListAsync(env, appTypes);

        result.ForEach(project =>
        {
            project.Apps = project.Apps
                .Where(app => appIdSet.Contains(app.Identity))
                .ToList();
        });

        result.RemoveAll(project => project.Apps.Count == 0);
        return result;
    }

    private List<PermissionNavDto> GetChildren(Guid parentId, IEnumerable<Permission> all, string domain = "")
    {
        return all.Where(p => p.ParentId == parentId)
            .OrderBy(p => p.Order).Select(p => new PermissionNavDto
            {
                Id = p.Id,
                Name = p.Name,
                Icon = p.Icon,
                Url = $"{domain?.EnsureTrailingSlash()}{p.Url?.TrimStart('/')}",
                Code = p.Code,
                PermissionType = p.Type,
                Children = GetChildren(p.Id, all, domain ?? "")
            }).ToList();
    }

    private async Task RemoveInvisibleMenu(string clientId, List<Permission> menuPermissions)
    {
        var appIds = menuPermissions.Select(p => p.AppId).Distinct().ToList();
        var hideAppIds = await GetHiddenAppIdsAsync(appIds, clientId);

        menuPermissions.RemoveAll(x => hideAppIds.Contains(x.AppId));
    }

    /// <summary>
    /// 根据全局导航可见性配置，获取对指定 client 不可见的应用标识集合
    /// </summary>
    private async Task<HashSet<string>> GetHiddenAppIdsAsync(IEnumerable<string> appIds, string clientId)
    {
        var appIdList = appIds.ToList();
        var appNavVisibles = await _globalNavVisibleRepository.GetListAsync(x => appIdList.Contains(x.AppId));

        return appNavVisibles
            .GroupBy(x => x.AppId)
            .Where(appGroup => ShouldHideApp(appGroup, clientId))
            .Select(group => group.Key)
            .ToHashSet();

        bool ShouldHideApp(IGrouping<string, GlobalNavVisible> appGroup, string clientId)
        {
            // Hide if any record is set to invisible
            if (appGroup.Any(nav => !nav.Visible))
                return true;

            var visibleRecords = appGroup.Where(nav => nav.Visible);

            // Show if there is a global visible record (ClientId is empty)
            if (visibleRecords.Any(nav => string.IsNullOrEmpty(nav.ClientId)))
                return false;

            // Only client-specific records, check if any matches the current client
            return !visibleRecords.Any(nav =>
                string.Equals(nav.ClientId, clientId, StringComparison.Ordinal));
        }
    }

    [EventHandler]
    public async Task GetPermissionNavDetailAsync(PermissionNavDetailQuery query)
    {
        var permission = await _permissionRepository.FindAsync(x => x.Id == query.MenuId)
            ?? throw new UserFriendlyException(errorCode: UserFriendlyExceptionCodes.PERMISSIION_NOT_FOUND);

        if (permission.Type == PermissionTypes.Api)
        {
            throw new UserFriendlyException(errorCode: UserFriendlyExceptionCodes.PERMISSIION_API_TYPE);
        }

        query.Result = new PermissionNavDetailDto
        {
            Id = permission.Id,
            Code = permission.Code,
            Name = permission.Name,
            Icon = permission.Icon,
            Url = permission.Url,
            MatchPattern = permission.MatchPattern,
            PermissionType = permission.Type
        };
    }
}
