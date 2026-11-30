// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

/// <summary>旧版 impersonation（<c>grant_type=impersonation</c>）的常量，仅为兼容老项目保留。</summary>
public static class LegacyImpersonationConsts
{
    /// <summary>旧版成员共用的 <c>[Obsolete]</c> 说明。</summary>
    public const string ObsoleteMessage =
        "Legacy impersonation is kept only for backward compatibility. Use token exchange (POST api/user/impersonate-token) instead.";

    /// <summary>旧版 token 里的操作者 claim；老项目按这个字符串读取，不能改。</summary>
    [Obsolete(ObsoleteMessage)]
    public const string ImpersonatorUserIdClaim = "https://masastack.com/security/identity/claims/impersonatorUserId";
}
