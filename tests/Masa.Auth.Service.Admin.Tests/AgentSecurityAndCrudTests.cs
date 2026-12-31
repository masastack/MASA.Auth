// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Data.Common;
using System.Linq.Expressions;
using Mapster;
using Microsoft.AspNetCore.Authorization;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Sso;
using Masa.Auth.Domain.Agents.Aggregates;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.Domain.Subjects.Aggregates;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.EntityFrameworkCore.Repositories;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Application.Agents;
using Masa.Auth.Service.Admin.Domain.Agents.Services;
using Masa.Auth.Service.Admin.Infrastructure.Attributes;
using Masa.Auth.Service.Admin.Infrastructure.Authorization;
using Masa.Auth.Service.Admin.Infrastructure.Auth;
using Masa.Auth.Service.Admin.Infrastructure.Seeding;
using Masa.Auth.Service.Admin.Mcp;
using Masa.Auth.Service.Admin.Services;
using Masa.Contrib.StackSdks.Config;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Repositories;
using Masa.BuildingBlocks.Data.UoW;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;
using DomainClient = Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.Client;
using Role = Masa.Auth.Domain.Permissions.Aggregates.Role;
using AddClientCommand = Masa.Auth.Service.Admin.Application.Sso.Commands.AddClientCommand;
using UpdateClientCommand = Masa.Auth.Service.Admin.Application.Sso.Commands.UpdateClientCommand;
using ClientDetailQuery = Masa.Auth.Service.Admin.Application.Sso.Queries.ClientDetailQuery;

namespace Masa.Auth.Service.Admin.Tests;

public class AgentAuthorizationAndTokenIsolationTests
{
    [Fact]
    public void AgentService_WriteEndpoints_RequireExplicitMasaAuthorizeCodes_ReadEndpoints_RequireLoginOnly()
    {
        var expectedWriteCodes = new Dictionary<string, string>
        {
            [nameof(AgentService.CreateAsync)] = ElementPermissionCodes.ApiAgentCreate,
            [nameof(AgentService.UpdateAsync)] = ElementPermissionCodes.ApiAgentUpdate,
            [nameof(AgentService.TransferOwnerAsync)] = ElementPermissionCodes.ApiAgentTransferOwner,
            [nameof(AgentService.EnableAsync)] = ElementPermissionCodes.ApiAgentControl,
            [nameof(AgentService.DisableAsync)] = ElementPermissionCodes.ApiAgentControl,
            [nameof(AgentService.RevokeTokensAsync)] = ElementPermissionCodes.ApiAgentControl,
            [nameof(AgentService.RemoveAsync)] = ElementPermissionCodes.ApiAgentControl,
            [nameof(AgentService.UpdateRolesAsync)] = ElementPermissionCodes.ApiAgentRole,
        };
        var readOnlyMethods = new[] { nameof(AgentService.ListAsync), nameof(AgentService.GetDetailAsync) };

        var methods = typeof(AgentService).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
        Assert.Equal(expectedWriteCodes.Keys.Concat(readOnlyMethods).OrderBy(k => k).ToArray(),
            methods.Select(m => m.Name).OrderBy(n => n).ToArray());

        foreach (var method in methods)
        {
            Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>());
            if (readOnlyMethods.Contains(method.Name))
            {
                // 读接口不维护 view 权限码：用普通 [Authorize] 仅要求登录（若写 [MasaAuthorize] 不带 Code 会按路径推导权限码导致 403）
                Assert.Empty(method.GetCustomAttributes<MasaAuthorizeAttribute>());
                Assert.Contains(method.GetCustomAttributes(typeof(AuthorizeAttribute), false), a => a.GetType() == typeof(AuthorizeAttribute));
            }
            else
            {
                Assert.DoesNotContain(method.GetCustomAttributes(typeof(AuthorizeAttribute), false), a => a.GetType() == typeof(AuthorizeAttribute));
                var attr = Assert.Single(method.GetCustomAttributes<MasaAuthorizeAttribute>());
                Assert.Equal(expectedWriteCodes[method.Name], attr.Code);
                Assert.True(string.IsNullOrEmpty(attr.Roles));
            }
        }

        const string serviceId = "auth-service-id";
        var auth = PermissionCatalog.Build(_ => "auth-web-id", _ => serviceId)
            .Single(s => s.SystemId == MasaStackProject.Auth.Name);
        foreach (var code in expectedWriteCodes.Values.Distinct())
        {
            var api = auth.Walk().Select(n => n.Spec)
                .Single(s => s.Type == PermissionTypes.Api && s.Code == code);
            Assert.Equal(MasaAuthorizeCode.Resolve(code, serviceId, "/api/agent"), api.ToPermission(MasaStackProject.Auth.Name).ReplenishCode);
        }
    }

    [Fact]
    public void IsMcpRestrictedToken_BlocksMcpAudienceAndAgent_AllowsNormalHumanToken()
    {
        const string mcpUri = "https://auth.example.com/mcp";
        ClaimsPrincipal P(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

        Assert.False(McpAuthResponses.IsMcpRestrictedToken(
            P(new Claim("sub", Guid.NewGuid().ToString()), new Claim("aud", "other-api")), mcpUri));
        Assert.False(McpAuthResponses.IsMcpRestrictedToken(
            P(new Claim("sub", "u"), new Claim("act", "{\"sub\":\"actor\"}")), mcpUri));

        Assert.True(McpAuthResponses.IsMcpRestrictedToken(P(new Claim("aud", mcpUri)), mcpUri));
        Assert.True(McpAuthResponses.IsMcpRestrictedToken(P(new Claim("aud", "other"), new Claim("aud", mcpUri)), mcpUri));
        Assert.True(McpAuthResponses.IsMcpRestrictedToken(P(new Claim("agent_id", Guid.NewGuid().ToString())), mcpUri));
        Assert.True(McpAuthResponses.IsMcpRestrictedToken(P(new Claim("principal_type", "agent")), mcpUri));
    }
}

public class AgentCommandAndQueryHandlerTests
{
    static AgentCommandAndQueryHandlerTests() => Masa.Auth.Service.Admin.Infrastructure.MapsterAdapterConfig.TypeAdapter();

    sealed class Harness : IDisposable
    {
        public readonly SqliteAuthDb Db;
        public readonly List<DomainClient> Clients = new();
        public List<string> LastSavedAllowedScopes { get; private set; } = new();
        public int? LastSavedAccessTokenLifetime { get; private set; }
        public readonly IConnectionMultiplexer Mux;
        public readonly Dictionary<string, string> Strings = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Hashes = new(StringComparer.Ordinal);
        public bool ThrowRedis { get; set; }
        public bool FailNextUowSave { get; set; }

        public readonly IEventBus EventBus;
        public readonly CommandHandler Handler;
        public readonly QueryHandler Queries;
        public Guid OwnerId { get; private set; }

        public Harness()
        {
            Db = new SqliteAuthDb();
            var db = Db.Context;

            var idb = StubProxy.Create<IDatabase>((method, args) =>
            {
                if (method.Name == "StringSetAsync")
                {
                    if (ThrowRedis) throw new InvalidOperationException("simulated redis outage");
                    Strings[args![0]!.ToString()!] = args[1]!.ToString() ?? "";
                    return (true, method.ReturnType == typeof(Task<bool>) ? Task.FromResult(true) : Task.CompletedTask);
                }
                if (method.Name == "HashSetAsync")
                {
                    if (ThrowRedis) throw new InvalidOperationException("simulated redis outage");
                    var key = args![0]!.ToString()!;
                    if (args[1] is HashEntry[] entries)
                        foreach (var e in entries) Hashes[$"{key}:{e.Name}"] = e.Value.ToString();
                    else
                        Hashes[$"{key}:{args[1]}"] = args[2]!.ToString() ?? "";
                    return (true, method.ReturnType == typeof(Task<bool>) ? Task.FromResult(true) : Task.CompletedTask);
                }
                if (method.Name == "HashDeleteAsync")
                {
                    var prefix = args![0]!.ToString() + ":";
                    if (args[1] is RedisValue single) Hashes.Remove(prefix + single);
                    else if (args[1] is RedisValue[] many) foreach (var m in many) Hashes.Remove(prefix + m);
                    return (true, method.ReturnType == typeof(Task<bool>) ? Task.FromResult(true) : Task.CompletedTask);
                }
                if (method.Name == "HashGetAllAsync")
                {
                    var prefix = args![0]!.ToString() + ":";
                    var entries = Hashes.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(kv => new HashEntry(kv.Key[prefix.Length..], kv.Value)).ToArray();
                    return (true, Task.FromResult(entries));
                }
                return (false, null);
            });
            Mux = StubProxy.Create<IConnectionMultiplexer>((method, _) =>
                method.Name == nameof(IConnectionMultiplexer.GetDatabase) ? (true, idb) : (false, null));

            QueryHandler? queries = null;
            EventBus = StubProxy.Create<IEventBus>((method, args) =>
            {
                if (method.Name == "PublishAsync" && args is { Length: > 0 } && args[0] is AgentDetailQuery aq)
                {
                    aq.Result = queries!.BuildDetailAsync(aq.Id).GetAwaiter().GetResult()!;
                    return (true, Task.CompletedTask);
                }
                if (method.Name != "PublishAsync" || args is not { Length: > 0 }) return (false, null);
                switch (args[0])
                {
                    case AddClientCommand add:
                    {
                        var client = add.AddClientDto.Adapt<DomainClient>();
                        client.SetClientType(add.AddClientDto.ClientType);
                        typeof(DomainClient).GetProperty(nameof(DomainClient.Enabled))!.SetValue(client, true);
                        Clients.Add(client);
                        return (true, Task.CompletedTask);
                    }
                    case UpdateClientCommand upd:
                    {
                        LastSavedAllowedScopes = new List<string>(upd.ClientDetailDto.AllowedScopes ?? new List<string>());
                        LastSavedAccessTokenLifetime = upd.ClientDetailDto.AccessTokenLifetime;
                        var existing = Clients.FirstOrDefault(c => c.Id == upd.ClientDetailDto.Id);
                        if (existing != null)
                            typeof(DomainClient).GetProperty(nameof(DomainClient.Enabled))!.SetValue(existing, upd.ClientDetailDto.Enabled);
                        return (true, Task.CompletedTask);
                    }
                    case ClientDetailQuery q:
                    {
                        var entity = Clients.FirstOrDefault(c => c.Id == q.ClientId);
                        q.Result = new ClientDetailDto
                        {
                            Id = q.ClientId,
                            ClientId = entity?.ClientId ?? "",
                            Enabled = entity?.Enabled ?? true,
                            AllowedGrantTypes = new List<string> { "client_credentials", "token-exchange" },
                            AllowedScopes = new List<string>(),
                            ClientSecrets = new List<ClientSecretDto>()
                        };
                        return (true, Task.CompletedTask);
                    }
                    default:
                        return (true, Task.CompletedTask);
                }
            });

            var uow = StubProxy.Create<IUnitOfWork>((method, _) =>
            {
                if (method.Name == "SaveChangesAsync")
                {
                    if (FailNextUowSave)
                    {
                        FailNextUowSave = false; // 仅首次保存失败，后续补偿保存正常执行
                        throw new InvalidOperationException("simulated Agent db save failure");
                    }
                    var n = db.SaveChangesAsync().GetAwaiter().GetResult();
                    return (true, method.ReturnType == typeof(Task<int>) ? Task.FromResult(n) : Task.CompletedTask);
                }
                return (false, null);
            });
            var agentRepo = new AgentRepository(db, uow);
            var clientRepo = StubProxy.Create<IClientRepository>((method, args) =>
            {
                if (method.Name == "FindAsync" && args is { Length: > 0 } && args[0] is LambdaExpression lambda)
                {
                    var pred = (Func<DomainClient, bool>)lambda.Compile();
                    return (true, Task.FromResult(Clients.FirstOrDefault(c => pred(c))));
                }
                if (method.Name == "RemoveAsync" && args is { Length: > 0 } && args[0] is DomainClient c)
                {
                    Clients.Remove(c);
                    return (true, Task.CompletedTask);
                }
                return (false, null);
            });

            var permissionEvaluator = new Mcp.McpPermissionEvaluator(db, EventBus, NullLogger<Mcp.McpPermissionEvaluator>.Instance);
            var catalogSync = new AgentCatalogSyncService(db, Mux, NullLogger<AgentCatalogSyncService>.Instance, permissionEvaluator);
            var revocation = new AgentRevocationDomainService(db, agentRepo, uow, Mux, catalogSync, NullLogger<AgentRevocationDomainService>.Instance);
            Handler = new CommandHandler(db, agentRepo, clientRepo, revocation, catalogSync, uow, EventBus, NullLogger<CommandHandler>.Instance);
            Queries = new QueryHandler(db);
            queries = Queries;

            var owner = new User("负责人", "owner", null, "owner01", null, "", "owner@example.com", "13800000000");
            typeof(User).GetProperty(nameof(User.Enabled))!.SetValue(owner, true);
            db.Set<User>().Add(owner);
            db.SaveChanges();
            OwnerId = owner.Id;
        }

        public async Task<CreateAgentResultDto> CreateAsync(string code, string name = "HR助手")
        {
            var cmd = new CreateAgentCommand(new CreateAgentDto
            {
                Code = code, Name = name, OwnerId = OwnerId
            });
            await Handler.CreateAgentAsync(cmd);
            return cmd.Result;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task CreateAgent_AutoCreatesMachineClient_WithoutHardcodedScope_AndWritesCatalogHash()
    {
        using var h = new Harness();
        var result = await h.CreateAsync("hr-bot", "HR助手");

        Assert.NotNull(result.GeneratedClientSecret);
        Assert.Single(h.Clients);
        // 新建 Client 不再硬编码预置 McpAuthScopes.All；运行期 MCP scope 由 SSO AgentMcpClientStore 动态放行
        Assert.Empty(h.LastSavedAllowedScopes);
        Assert.Equal(AgentAuthRedisKeys.DefaultAgentAccessTokenLifetimeSeconds, h.LastSavedAccessTokenLifetime);

        var hashKey = AgentAuthRedisKeys.CatalogHashKey + ":agent-hr-bot";
        Assert.True(h.Hashes.ContainsKey(hashKey));
        using var doc = JsonDocument.Parse(h.Hashes[hashKey]);
        Assert.Equal(result.Agent.Id.ToString(), doc.RootElement.GetProperty("AgentId").GetString());
        Assert.True(doc.RootElement.GetProperty("AgentEnabled").GetBoolean());
    }

    [Fact]
    public async Task CreateAgent_InvalidName_RejectedWithoutOrphanClient()
    {
        using var h = new Harness();
        await Assert.ThrowsAsync<UserFriendlyException>(() => h.Handler.CreateAgentAsync(new CreateAgentCommand(new CreateAgentDto
        {
            Code = "too-long", Name = new string('名', 51), OwnerId = h.OwnerId
        })));
        Assert.Empty(h.Clients);
    }

    [Fact]
    public async Task CreateAgent_WhenAgentDbInsertFails_CompensatesAndRemovesCreatedClient()
    {
        using var h = new Harness();
        h.FailNextUowSave = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.CreateAsync("comp-bot"));

        // Agent 落库失败后，刚自动创建的 Client 必须被补偿删除（不留下密钥未知的孤儿 Client）
        Assert.Empty(h.Clients);
        Assert.False(h.Hashes.ContainsKey(AgentAuthRedisKeys.CatalogHashKey + ":agent-comp-bot"));
    }

    [Fact]
    public async Task UpdateRoles_DifferentialSave_DoesNotDuplicate_AndPaginationRoleCountIsReal()
    {
        using var h = new Harness();
        var r1 = new Role("角色1", "role-1", null, true, 0, RoleTypes.Domain);
        var r2 = new Role("角色2", "role-2", null, true, 0, RoleTypes.Domain);
        h.Db.Context.Set<Role>().AddRange(r1, r2);
        await h.Db.Context.SaveChangesAsync();

        var created = await h.CreateAsync("role-bot");
        var id = created.Agent.Id;

        await h.Handler.UpdateRolesAsync(new UpdateAgentRolesCommand(id, new List<Guid> { r1.Id, r2.Id }));
        await h.Handler.UpdateRolesAsync(new UpdateAgentRolesCommand(id, new List<Guid> { r1.Id, r2.Id }));
        Assert.Equal(2, (await h.Queries.BuildDetailAsync(id))!.Roles.Count);

        await h.Handler.UpdateRolesAsync(new UpdateAgentRolesCommand(id, new List<Guid> { r2.Id }));
        Assert.Single((await h.Queries.BuildDetailAsync(id))!.Roles);

        await h.Handler.UpdateRolesAsync(new UpdateAgentRolesCommand(id, new List<Guid> { r1.Id, r2.Id }));
        var pageQuery = new AgentPaginationQuery(new GetAgentPaginationDto { Page = 1, PageSize = 10 });
        await h.Queries.GetAgentPaginationAsync(pageQuery);
        Assert.Equal(2, Assert.Single(pageQuery.Result.Items).RoleCount);
    }

    [Fact]
    public async Task DisableAgent_WritesRedisWatermarkBeforeDb_AndAbortsDbOnRedisOutage()
    {
        using var h = new Harness();
        var created = await h.CreateAsync("safe-bot");
        var id = created.Agent.Id;

        h.ThrowRedis = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Handler.SetEnabledAsync(new SetAgentEnabledCommand(id, false)));
        h.Db.Context.ChangeTracker.Clear();
        Assert.True(await h.Db.Context.Set<Agent>().Where(a => a.Id == id).Select(a => a.Enabled).SingleAsync());

        h.ThrowRedis = false;
        await h.Handler.SetEnabledAsync(new SetAgentEnabledCommand(id, false));
        Assert.False(await h.Db.Context.Set<Agent>().Where(a => a.Id == id).Select(a => a.Enabled).SingleAsync());
        Assert.Contains(AgentAuthRedisKeys.RevokedAtKey(id), h.Strings.Keys);
        Assert.False(JsonDocument.Parse(h.Hashes[AgentAuthRedisKeys.CatalogHashKey + ":agent-safe-bot"])
            .RootElement.GetProperty("AgentEnabled").GetBoolean());
        Assert.DoesNotContain(h.Clients, c => c.Enabled);

        // 停用会同步禁用 Client，启用必须能一并恢复 Client（不能因 Client 当前未启用被前置检查拦住）
        await h.Handler.SetEnabledAsync(new SetAgentEnabledCommand(id, true));
        h.Db.Context.ChangeTracker.Clear();
        Assert.True(await h.Db.Context.Set<Agent>().Where(a => a.Id == id).Select(a => a.Enabled).SingleAsync());
        Assert.Contains(h.Clients, c => c.Enabled);
        Assert.True(JsonDocument.Parse(h.Hashes[AgentAuthRedisKeys.CatalogHashKey + ":agent-safe-bot"])
            .RootElement.GetProperty("AgentEnabled").GetBoolean());
    }

    [Fact]
    public async Task DisablingUser_OwnerReclaim_DisablesOwnedAgentsAndClient()
    {
        using var h = new Harness();
        var created = await h.CreateAsync("owned-bot");
        var id = created.Agent.Id;

        await h.Handler.DisableAgentsOwnedByUserAsync(new DisableAgentsOwnedByUserCommand(h.OwnerId));

        h.Db.Context.ChangeTracker.Clear();
        Assert.False(await h.Db.Context.Set<Agent>().Where(a => a.Id == id).Select(a => a.Enabled).SingleAsync());
        Assert.DoesNotContain(h.Clients, c => c.Enabled);
        Assert.Contains(AgentAuthRedisKeys.RevokedAtKey(id), h.Strings.Keys);
        Assert.False(JsonDocument.Parse(h.Hashes[AgentAuthRedisKeys.CatalogHashKey + ":agent-owned-bot"])
            .RootElement.GetProperty("AgentEnabled").GetBoolean());

        // 再次回收（已停用）不重复处理、不抛错
        await h.Handler.DisableAgentsOwnedByUserAsync(new DisableAgentsOwnedByUserCommand(h.OwnerId));
    }
}
