// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.BuildingBlocks.Service.Caller;
using LegacyImpersonationConsts = Masa.Auth.Contracts.Admin.Infrastructure.Constants.LegacyImpersonationConsts;

namespace Masa.Auth.Web.Sso.Infrastructure.Validations;

/// <summary>旧版模拟登录授权（<c>grant_type=impersonation</c>，已过时）：凭 Admin 签发的票据换 token。新流程见 <see cref="TokenExchangeGrantValidator"/>。</summary>
[Obsolete(LegacyImpersonationConsts.ObsoleteMessage)]
public class ImpersonationGrantValidator : IExtensionGrantValidator
{
    readonly ICallerFactory _callerFactory;
    readonly ILogger<ImpersonationGrantValidator> _logger;
    public string GrantType { get; } = BuildingBlocks.Authentication.OpenIdConnect.Models.Constans.GrantType.IMPERSONATION;

    public ImpersonationGrantValidator(ICallerFactory callerFactory, ILogger<ImpersonationGrantValidator> logger)
    {
        _callerFactory = callerFactory;
        _logger = logger;
    }

    public async Task ValidateAsync(ExtensionGrantValidationContext context)
    {
        try
        {
            var impersonationToken = context.Request.Raw["impersonationToken"];
            var environment = context.Request.Raw["environment"] ?? string.Empty;
            if (string.IsNullOrEmpty(impersonationToken))
            {
                context.Result = new GrantValidationResult
                {
                    IsError = true,
                    Error = SsoErrorCodes.MUST_PROVIDER_IMPERSONATION_TOKEN,
                    ErrorDescription = Masa.BuildingBlocks.Globalization.I18n.I18n.T(SsoErrorCodes.MUST_PROVIDER_IMPERSONATION_TOKEN)
                };
                return;
            }

            // Stack.Sdks 已移除 GetImpersonateAsync：用 AddAuthClient 注册的命名 caller 发同一个请求
            var caller = _callerFactory.Create(Masa.Contrib.StackSdks.Auth.Constants.DEFAULT_CLIENT_NAME);
            var cacheItem = await caller.GetAsync<object, LegacyImpersonationTicket>(
                "api/user/impersonate",
                new { ImpersonationToken = impersonationToken, Environment = environment });
            if (cacheItem is null)
            {
                context.Result = new GrantValidationResult
                {
                    IsError = true,
                    Error = SsoErrorCodes.IMPERSONATED_USER_NOT_EXIST,
                    ErrorDescription = Masa.BuildingBlocks.Globalization.I18n.I18n.T(SsoErrorCodes.IMPERSONATED_USER_NOT_EXIST)
                };
                return;
            }

            var claims = new List<Claim>();

            if (!cacheItem.IsBackToImpersonator)
            {
                claims.Add(new Claim(LegacyImpersonationConsts.ImpersonatorUserIdClaim, cacheItem.ImpersonatorUserId.ToString()));
            }

            context.Result = new GrantValidationResult(cacheItem.TargetUserId.ToString(), "impersonation", claims);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Extension grant {GrantType} rejected. clientId:{ClientId}, error:{ErrorMessage}",
                GrantType, context.Request.Client?.ClientId, ex.Message);
            context.Result = new GrantValidationResult(
                TokenRequestErrors.InvalidGrant,
                ex.Message);
        }
    }
}

/// <summary>Admin <c>GET api/user/impersonate</c> 返回的票据（JSON 为 camelCase）。</summary>
[Obsolete(LegacyImpersonationConsts.ObsoleteMessage)]
internal sealed class LegacyImpersonationTicket
{
    public Guid ImpersonatorUserId { get; set; }

    public Guid TargetUserId { get; set; }

    public bool IsBackToImpersonator { get; set; }
}
