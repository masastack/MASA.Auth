// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Web.Sso.Infrastructure.Mcp;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>测试用内存版 <see cref="IMcpResourceCatalog"/>：返回指定的启用 MCP scope 集合。</summary>
internal sealed class StubMcpResourceCatalog : IMcpResourceCatalog
{
    readonly IReadOnlySet<string> _scopes;

    public StubMcpResourceCatalog(params string[] scopes)
    {
        _scopes = new HashSet<string>(scopes ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    public Task<IReadOnlySet<string>> GetScopeNamesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_scopes);
}
