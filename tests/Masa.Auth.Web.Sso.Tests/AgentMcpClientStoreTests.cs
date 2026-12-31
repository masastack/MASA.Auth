// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using IdentityServer4.Models;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Cimd;
using Masa.Auth.Web.Sso.Infrastructure.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using IMasaOidcClientStore = Masa.BuildingBlocks.Authentication.OpenIdConnect.Storage.Stores.IClientStore;

namespace Masa.Auth.Web.Sso.Tests;

public class AgentMcpClientStoreTests
{
    const string ClientId = "bound-agent-client";

    class ModelProxy : DispatchProxy
    {
        public static string[] Scopes = { "api1" };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null || !targetMethod.Name.StartsWith("FindClientById", StringComparison.Ordinal)) return null;
            var taskResultType = targetMethod.ReturnType.GetGenericArguments()[0];
            var ctor = taskResultType.GetConstructors().First(c => c.GetParameters().Length == 9);
            var model = ctor.Invoke(new object[]
            {
                ClientId, "测试客户端", "", "", "",
                new List<string>(), new List<string>(),
                new List<string> { "client_credentials" },
                new List<string>(Scopes)
            });

            return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(taskResultType).Invoke(null, new[] { model });
        }
    }

    sealed class StaticAgentCatalog : IAgentCatalogClient
    {
        public bool Bound { get; set; }

        public Task<AgentCatalogEntry?> ResolveAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentCatalogEntry?>(Bound
                ? new AgentCatalogEntry { AgentId = Guid.NewGuid(), AgentCode = "a", AgentEnabled = true }
                : null);
    }

    static async Task<(Client Result, AgentMcpClientStore Store)> RunAsync(bool bound)
    {
        ModelProxy.Scopes = new[] { "api1" };
        var masaStore = new MasaClientStore(DispatchProxy.Create<IMasaOidcClientStore, ModelProxy>());
        var cimStore = new CimDClientStore(masaStore, null!, new HttpContextAccessor());
        var agentCatalog = new StaticAgentCatalog { Bound = bound };
        var store = new AgentMcpClientStore(cimStore, agentCatalog,
            new StubMcpResourceCatalog("mcp.auth.user.read", "course.order.read"),
            NullLogger<AgentMcpClientStore>.Instance);
        var result = await store.FindClientByIdAsync(ClientId);
        return (result, store);
    }

    [Fact]
    public async Task Bound_agent_client_allowed_scopes_include_all_enabled_mcp_scopes()
    {
        var (result, _) = await RunAsync(bound: true);
        Assert.NotNull(result);
        Assert.Contains("api1", result.AllowedScopes);
        Assert.Contains("mcp.auth.user.read", result.AllowedScopes);
        Assert.Contains("course.order.read", result.AllowedScopes);
    }

    [Fact]
    public async Task Unbound_client_allowed_scopes_are_unchanged()
    {
        var (result, _) = await RunAsync(bound: false);
        Assert.Equal(new[] { "api1" }, result.AllowedScopes);
    }
}
