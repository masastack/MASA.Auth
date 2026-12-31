// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Service.Admin.Mcp;

namespace Masa.Auth.Service.Admin.Infrastructure.Authorization;

/// <summary>
/// 请求实际校验的权限码（纯函数，测试固定）：
/// - 没写显式 Code：按请求路径推导（路径 → 小写、以 '.' 分隔），再补 <c>{appId}.</c> 前缀，与种子 Api 行的
///   <c>ReplenishCode = {AppId}.{Code}</c> 对齐（踢人端点走这条）；
/// - 写了显式 Code（如多个读端点共用的 <c>api.online-user.view</c>）：同样补 <c>{appId}.</c> 前缀后再比——
///   此前显式 Code 被原样拿去和带前缀的 ReplenishCode 比，永远匹配不上，显式 Code 实际不可用；
///   已经带了该前缀的写法不重复补。appId 取不到（策略里没有 DefaultRuleCodeRequirement）时保持原样，
///   与旧行为一致（最终匹配不上而 403，不会放行）。
/// </summary>
internal static class MasaAuthorizeCode
{
    public static string Resolve(string? explicitCode, string appId, string requestPath)
    {
        if (string.IsNullOrWhiteSpace(explicitCode))
        {
            //dafault code rule
            var derived = Regex.Replace(requestPath, @"\\", ".");
            derived = Regex.Replace(derived, "/", ".").Trim('.').ToLower();
            return $"{appId}.{derived}";
        }

        return string.IsNullOrEmpty(appId)
               || explicitCode.StartsWith(appId + ".", StringComparison.OrdinalIgnoreCase)
            ? explicitCode
            : $"{appId}.{explicitCode}";
    }
}

/// <summary>
/// all route with delegate use Authorize Attribute into this,and will Authorization code
/// </summary>
public class CodeAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    readonly AuthorizationMiddlewareResultHandler defaultHandler = new();
    readonly IMasaAuthorizeDataProvider _masaAuthorizeDataProvider;
    readonly ILogger<CodeAuthorizationMiddlewareResultHandler> _logger;
    readonly IMultiEnvironmentMasaStackConfig _multiEnvironmentMasaStackConfig;
    readonly IMultiEnvironmentUserContext _multiEnvironmentUserContext;

    public CodeAuthorizationMiddlewareResultHandler(
        IMasaAuthorizeDataProvider masaAuthorizeDataProvider,
        ILogger<CodeAuthorizationMiddlewareResultHandler> logger,
        IMultiEnvironmentMasaStackConfig multiEnvironmentMasaStackConfig,
        IMultiEnvironmentUserContext multiEnvironmentUserContext)
    {
        _masaAuthorizeDataProvider = masaAuthorizeDataProvider;
        _logger = logger;
        _multiEnvironmentMasaStackConfig = multiEnvironmentMasaStackConfig;
        _multiEnvironmentUserContext = multiEnvironmentUserContext;
    }

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        //Enhance the default challenge or forbid responses.
        var endpoint = context.GetEndpoint();
        var masaAuthorizeAttribute = endpoint?.Metadata.GetMetadata<MasaAuthorizeAttribute>();
        var requirement = policy.Requirements.Where(r => r is DefaultRuleCodeRequirement)
            .Select(r => r as DefaultRuleCodeRequirement).FirstOrDefault();

        // 非 MASA RBAC 权限策略（例如 SDK 的 /mcp 独立 audience/scope 授权策略）：严格交给默认处理器执行
        // authorizeResult（MCP 的 403 insufficient_scope 挑战头由 SDK 外层的 McpAuthorizationMiddlewareResultHandler 装饰器统一输出）。
        if (masaAuthorizeAttribute == null && requirement == null)
        {
            await defaultHandler.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        if (masaAuthorizeAttribute == null && context.User.Identity?.IsAuthenticated is true)
        {
            await next(context);
            return;
        }

        if (masaAuthorizeAttribute != null)
        {
            if (masaAuthorizeAttribute.Roles?.Split(',').ToList()
                .Intersect(await _masaAuthorizeDataProvider.GetRolesAsync()).Any() == true)
            {
                _logger.LogInformation("----- authentication role passed");
                await next(context);
                return;
            }
        }
        
        var code = masaAuthorizeAttribute?.Code;
        var appId = string.Empty;
        if (requirement != null)
        {
            appId = _multiEnvironmentMasaStackConfig.SetEnvironment(_multiEnvironmentUserContext.Environment ?? "").GetServiceId(requirement.Project);
        }
        code = MasaAuthorizeCode.Resolve(code, appId, context.Request.Path);

        if (!(await _masaAuthorizeDataProvider.GetAllowCodesAsync(appId)).WildCardContains(code))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            _logger.LogError("authentication failed code {0}", code);
            //Fall back to the default implementation.
            await defaultHandler.HandleAsync(next, context, policy, authorizeResult);
            return;
        }
        await next(context);
    }
}
