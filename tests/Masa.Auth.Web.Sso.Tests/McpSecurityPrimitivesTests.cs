// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdentityServer4.Models;
using IdentityServer4.Validation;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

public class McpRedirectUriValidatorTests
{
    readonly McpRedirectUriValidator _validator = new(new StrictRedirectUriValidator());

    [Theory]
    [InlineData("http://127.0.0.1:8080/cb", "http://127.0.0.1:51234/cb", true)]
    [InlineData("http://127.0.0.1/cb", "http://127.0.0.1:51234/cb", true)]
    [InlineData("http://localhost:3000/cb", "http://localhost:49999/cb", true)]
    [InlineData("http://127.0.0.1:8080/cb", "http://localhost:8080/cb", false)] // 127.0.0.1 与 localhost 不互混
    [InlineData("http://127.0.0.1:8080/cb", "http://127.0.0.1:51234/other", false)] // path 必须一致
    [InlineData("http://127.0.0.1:8080/cb", "http://127.0.0.1:51234/cb?x=1", false)] // query 必须一致
    [InlineData("http://127.0.0.1:8080/cb", "https://127.0.0.1:51234/cb", false)]
    public async Task Loopback_redirect_allows_random_port_for_dynamic_cimd_with_strict_host_and_path(string registered, string requested, bool expected)
    {
        var client = new Client { RedirectUris = { registered } };
        CimDClientMarker.MarkDynamicCimd(client);
        Assert.Equal(expected, await _validator.IsRedirectUriValidAsync(requested, client));
    }

    [Fact]
    public async Task Pre_registered_client_loopback_redirect_keeps_strict_port_match()
    {
        var client = new Client { RedirectUris = { "http://127.0.0.1:8080/cb" } };
        Assert.False(await _validator.IsRedirectUriValidAsync("http://127.0.0.1:51234/cb", client));
        Assert.True(await _validator.IsRedirectUriValidAsync("http://127.0.0.1:8080/cb", client));
    }

    [Fact]
    public async Task Cimd_non_loopback_requires_ordinal_exact_and_https()
    {
        var client = new Client { RedirectUris = { "https://client.example.com/cb" } };
        CimDClientMarker.MarkDynamicCimd(client);

        Assert.True(await _validator.IsRedirectUriValidAsync("https://client.example.com/cb", client));
        Assert.False(await _validator.IsRedirectUriValidAsync("https://client.example.com/CB", client));
        Assert.False(await _validator.IsRedirectUriValidAsync("http://client.example.com/cb", client));
    }

    [Fact]
    public async Task Pre_registered_human_client_keeps_existing_case_insensitive_behavior()
    {
        var client = new Client { RedirectUris = { "https://human.example.com/cb" } };
        Assert.True(await _validator.IsRedirectUriValidAsync("https://human.example.com/CB", client));
    }
}

public class McpResourceNarrowingTests
{
    [Fact]
    public void NarrowToResourceAndScopes_keeps_exact_aud_and_raw_scope_values()
    {
        var apiA = new IdentityServer4.Models.ApiResource { Name = "https://mcp-a.example.com/" };
        var apiB = new IdentityServer4.Models.ApiResource { Name = "https://mcp-b.example.com/" };
        var resources = new Resources
        {
            IdentityResources = new List<IdentityResource> { new() { Name = "openid" } },
            ApiResources = new List<IdentityServer4.Models.ApiResource> { apiA, apiB },
            ApiScopes = new List<ApiScope> { new("mcp.a.read"), new("mcp.a.write"), new("mcp.b.read") },
            OfflineAccess = true
        };
        var result = new ResourceValidationResult(resources)
        {
            ParsedScopes = new List<ParsedScopeValue>
            {
                new("openid"), new("mcp.a.read"), new("mcp.a.write"), new("mcp.b.read"), new("offline_access")
            }.ToHashSet()
        };

        var ok = McpResourceValidator.NarrowToResourceAndScopes(
            result, apiA, new[] { "mcp.a.read" }, keepIdentityResources: false, keepOfflineAccess: false);

        Assert.True(ok);
        Assert.Equal(new[] { "mcp.a.read" }, result.RawScopeValues.ToArray());
        Assert.Single(result.Resources.ApiResources);
        Assert.Equal("https://mcp-a.example.com/", result.Resources.ApiResources.Single().Name);
        Assert.Single(result.Resources.ApiScopes);
        Assert.Equal("mcp.a.read", result.Resources.ApiScopes.Single().Name);
        Assert.Empty(result.Resources.IdentityResources);
        Assert.False(result.Resources.OfflineAccess);
    }

    [Fact]
    public void NarrowTo_empty_scopes_returns_false_so_caller_rejects_invalid_scope()
    {
        var apiA = new IdentityServer4.Models.ApiResource { Name = "https://mcp-a.example.com/" };
        var result = new ResourceValidationResult { Resources = new Resources() };
        Assert.False(McpResourceValidator.NarrowToResourceAndScopes(result, apiA, Array.Empty<string>()));
    }

}