// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Subjects;

/// <summary>旧版模拟登录（<c>POST api/user/impersonate</c>）的出参：随机票据。</summary>
[Obsolete(LegacyImpersonationConsts.ObsoleteMessage)]
public class ImpersonateOutput
{
    public string ImpersonationToken { get; set; } = string.Empty;
}
