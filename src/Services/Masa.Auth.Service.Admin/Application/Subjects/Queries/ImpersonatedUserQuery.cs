// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Service.Admin.Application.Subjects.Queries;

[Obsolete(LegacyImpersonationConsts.ObsoleteMessage)]
public record ImpersonatedUserQuery(string ImpersonationToken) : Query<ImpersonationCacheItem>
{
    public override ImpersonationCacheItem Result { get; set; } = new();
}
