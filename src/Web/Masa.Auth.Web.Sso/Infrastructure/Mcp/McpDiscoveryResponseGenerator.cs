// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.ResponseHandling;

namespace Masa.Auth.Web.Sso.Infrastructure.Mcp;

/// <summary>Discovery 元数据扩展：声明 CIMD 与 RFC 9207 iss 参数（不改动原有 PKCE 方法列表）。</summary>
public sealed class McpDiscoveryResponseGenerator : IDiscoveryResponseGenerator
{
    readonly DiscoveryResponseGenerator _inner;

    public McpDiscoveryResponseGenerator(DiscoveryResponseGenerator inner)
    {
        _inner = inner;
    }

    public async Task<Dictionary<string, object>> CreateDiscoveryDocumentAsync(string baseUrl, string issuerUri)
    {
        var doc = await _inner.CreateDiscoveryDocumentAsync(baseUrl, issuerUri);
        doc["client_id_metadata_document_supported"] = true;
        doc["authorization_response_iss_parameter_supported"] = true;
        return doc;
    }

    public Task<IEnumerable<IdentityServer4.Models.JsonWebKey>> CreateJwkDocumentAsync() => _inner.CreateJwkDocumentAsync();
}
