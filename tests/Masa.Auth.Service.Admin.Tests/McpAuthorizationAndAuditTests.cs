// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Collections.Concurrent;
using System.Security.Claims;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Domain.Agents.Aggregates;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.Service.Admin.Application.Permissions;
using Masa.Auth.Service.Admin.Application.Permissions.Queries;
using Masa.Auth.Service.Admin.Infrastructure.CacheModels;
using Masa.Auth.Service.Admin.Mcp;
using Masa.BuildingBlocks.Caching;
using Masa.BuildingBlocks.Dispatcher.Events;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using PermissionTypes = Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum.PermissionTypes;
using RoleTypes = Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum.RoleTypes;

namespace Masa.Auth.Service.Admin.Tests;

public class McpPermissionEvaluatorTests
{
    const string AuthAppId = "auth-service";
    static readonly Guid UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));


    sealed class Fixture : IDisposable
    {
        readonly List<Guid> _grantedRolePermissionIds = new();

        public SqliteAuthDb Db { get; }
        public Permission Permission { get; }
        public Role Role { get; }
        public Agent Agent { get; }
        public McpPermissionEvaluator Checker { get; }

        public Task<McpPermissionDecision> CheckAsync(ClaimsPrincipal user, string scope, CancellationToken ct = default) =>
            Checker.CheckAsync(AuthAppId, user.FindFirst("sub")?.Value, user.FindFirst("agent_id")?.Value, scope, ct);
        public List<string> UserCodes { get; } = new();
        public bool ThrowOnPublish { get; set; }

        public Fixture(bool seedPermission = true)
        {
            Db = new SqliteAuthDb();
            var permission = new Permission(Guid.NewGuid(), "Masa.Auth", AuthAppId, "MCP 用户查询", AuthMcpScopes.UserRead, "", "", 1, PermissionTypes.Api);
            if (seedPermission) Db.Context.Set<Permission>().Add(permission);
            Permission = permission;

            var role = new Role("MCP USER", "mcp.user", "", true, 0, RoleTypes.Domain);
            Db.Context.Set<Role>().Add(role);
            Role = role;
            var agent = new Agent("rbac-agent", "RBAC Agent", "", "", UserId, null, "rbac-agent-client");
            agent.SetRoles(new[] { role.Id });
            Db.Context.Set<Agent>().Add(agent);
            Agent = agent;
            Db.Context.SaveChanges();

            // PermissionsByRoleQuery 走真实 QueryHandler + SQLite（角色直接挂的权限 Id），缓存桩返回空集合触发回源 DB；
            // 每次 new 一个 handler，避免 handler 级 memo 跨 CheckAsync 缓存旧结果
            var cacheClient = StubProxy.Create<IDistributedCacheClient>((method, _) =>
                method.Name == "GetListAsync"
                    ? (true, Task.FromResult<IEnumerable<CacheRole>>(Array.Empty<CacheRole>()))
                    : (false, null));
            var eventBus = StubProxy.Create<IEventBus>((method, args) =>
            {
                if (method.Name != "PublishAsync" || args is not { Length: > 0 } || args[0] is not object evt)
                    return (false, null);
                if (ThrowOnPublish) throw new InvalidOperationException("simulated cache/db outage");
                switch (evt)
                {
                    case UserApiPermissionCodeQuery q:
                        q.Result = new List<string>(UserCodes);
                        return (true, Task.CompletedTask);
                    case PermissionsByRoleQuery q:
                        new QueryHandler(null!, null!, Db.Context, null!, cacheClient, null!, NullLogger<QueryHandler>.Instance, null!, null!)
                            .GetPermissionsByRoleAsync(q).GetAwaiter().GetResult();
                        return (true, Task.CompletedTask);
                }
                return (true, Task.CompletedTask);
            });
            Checker = new McpPermissionEvaluator(Db.Context, eventBus, NullLogger<McpPermissionEvaluator>.Instance);
        }

        public void GrantRolePermission(params Guid[] permissionIds)
        {
            _grantedRolePermissionIds.AddRange(permissionIds);
            Role.BindPermissions(_grantedRolePermissionIds
                .Select(id => new SubjectPermissionRelationDto(id, true)).ToList());
            Db.Context.SaveChanges();
        }

        public void Dispose() => Db.Dispose();
    }

    static ClaimsPrincipal AgentPrincipal(Guid agentId) => Principal(
        new Claim("sub", agentId.ToString()),
        new Claim("agent_id", agentId.ToString()),
        new Claim("principal_type", "agent"));

    [Fact]
    public async Task Missing_permission_row_denies()
    {
        using var f = new Fixture(seedPermission: false);
        var decision = await f.CheckAsync(Principal(new Claim("sub", UserId.ToString())), AuthMcpScopes.UserRead);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public async Task User_and_obo_subjects_use_user_api_permission_code()
    {
        using var f = new Fixture();
        var denied = await f.CheckAsync(Principal(new Claim("sub", UserId.ToString())), AuthMcpScopes.UserRead);
        Assert.False(denied.Allowed);

        // UserApiPermissionCodeQuery 返回 ReplenishCode 形式（"{AppId}.{Code}"）
        f.UserCodes.Add($"{AuthAppId}.{AuthMcpScopes.UserRead}");
        var human = await f.CheckAsync(Principal(new Claim("sub", UserId.ToString())), AuthMcpScopes.UserRead);
        Assert.True(human.Allowed, human.Reason);

        var obo = await f.CheckAsync(Principal(
            new Claim("sub", UserId.ToString()),
            new Claim("principal_type", "user_delegated"),
            new Claim("agent_id", f.Agent.Id.ToString())), AuthMcpScopes.UserRead);
        Assert.True(obo.Allowed, obo.Reason);
    }

    [Fact]
    public async Task Autonomous_agent_uses_role_permissions()
    {
        using var f = new Fixture();
        var principal = AgentPrincipal(f.Agent.Id);

        Assert.False((await f.CheckAsync(principal, AuthMcpScopes.UserRead)).Allowed);

        f.GrantRolePermission(f.Permission.Id);
        var allowed = await f.CheckAsync(principal, AuthMcpScopes.UserRead);
        Assert.True(allowed.Allowed, allowed.Reason);
    }

    [Fact]
    public async Task Subject_kind_is_derived_from_sub_and_agent_id_without_principal_type()
    {
        using var f = new Fixture();
        f.GrantRolePermission(f.Permission.Id);

        // 自主 Agent 无 principal_type claim：sub 与 agent_id 为同一 Guid（格式可不同）即按 Agent 角色判定
        var autonomous = Principal(
            new Claim("sub", f.Agent.Id.ToString()),
            new Claim("agent_id", f.Agent.Id.ToString("N")));
        Assert.True((await f.CheckAsync(autonomous, AuthMcpScopes.UserRead)).Allowed);

        // OBO 无 principal_type claim：虽然带 agent_id 且 Agent 已授权，仍按 sub 用户权限判定
        var obo = Principal(
            new Claim("sub", UserId.ToString()),
            new Claim("agent_id", f.Agent.Id.ToString()),
            new Claim("act", $"{{\"sub\":\"{f.Agent.Id}\"}}"));
        Assert.False((await f.CheckAsync(obo, AuthMcpScopes.UserRead)).Allowed);

        f.UserCodes.Add($"{AuthAppId}.{AuthMcpScopes.UserRead}");
        Assert.True((await f.CheckAsync(obo, AuthMcpScopes.UserRead)).Allowed);
    }

    [Fact]
    public async Task Autonomous_agent_gets_api_through_granted_element_binding()
    {
        using var f = new Fixture();
        // 复刻授权树实际授予结果：RolePermission 里只有 Element.Id，没有绑定的 Api.Id
        var element = new Permission(Guid.NewGuid(), "Masa.Auth", "auth-web", "MCP 用户查询", "mcp.user.read", "", "", 1, PermissionTypes.Element);
        f.Db.Context.Set<Permission>().Add(element);
        await f.Db.Context.SaveChangesAsync();
        f.GrantRolePermission(element.Id);

        var principal = AgentPrincipal(f.Agent.Id);
        Assert.False((await f.CheckAsync(principal, AuthMcpScopes.UserRead)).Allowed);

        f.Db.Context.Set<PermissionRelation>().Add(new PermissionRelation(element.Id, f.Permission.Id));
        var roleReadApi = new Permission(Guid.NewGuid(), "Masa.Auth", AuthAppId, "MCP 角色查询", AuthMcpScopes.RoleRead, "", "", 2, PermissionTypes.Api);
        f.Db.Context.Set<Permission>().Add(roleReadApi);
        await f.Db.Context.SaveChangesAsync();

        Assert.True((await f.CheckAsync(principal, AuthMcpScopes.UserRead)).Allowed);
        // 只绑定了 UserRead 的 Element，不放行 RoleRead
        Assert.False((await f.CheckAsync(principal, AuthMcpScopes.RoleRead)).Allowed);
    }

    [Fact]
    public async Task Disabled_agent_is_denied_even_with_role_permission()
    {
        using var f = new Fixture();
        f.GrantRolePermission(f.Permission.Id);
        f.Agent.Disable();
        await f.Db.Context.SaveChangesAsync();
        var principal = AgentPrincipal(f.Agent.Id);
        Assert.False((await f.CheckAsync(principal, AuthMcpScopes.UserRead)).Allowed);
    }

    [Fact]
    public async Task Query_failure_fails_closed()
    {
        using var f = new Fixture();
        f.ThrowOnPublish = true;
        var decision = await f.CheckAsync(Principal(new Claim("sub", UserId.ToString())), AuthMcpScopes.UserRead);
        Assert.False(decision.Allowed);

        var agentDecision = await f.CheckAsync(AgentPrincipal(f.Agent.Id), AuthMcpScopes.UserRead);
        Assert.False(agentDecision.Allowed);
    }
}

public class McpToolAuditTests
{
    sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);
        public void Dispose() { }

        sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception));
        }
    }

    static (HttpContextAccessor Accessor, CapturingLoggerProvider Logs) AccessorOf(ClaimsPrincipal? user)
    {
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection().AddLogging(b => b.AddProvider(provider)).BuildServiceProvider();
        return (new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = user ?? new ClaimsPrincipal(), RequestServices = services } }, provider);
    }

    [Fact]
    public async Task Successful_call_logs_structured_identity_without_arguments()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", "user-1"), new Claim("client_id", "agent-client"), new Claim("agent_id", "agent-1"),
            new Claim("principal_type", "user_delegated"), new Claim("act", "{\"sub\":\"agent-sub\"}"),
            new Claim("jti", "jti-1"), new Claim("scope", "mcp.auth.user.read mcp.auth.role.read")
        }, "test"));
        var (accessor, logs) = AccessorOf(user);

        var result = await McpToolAudit.ExecuteAsync(accessor, "search_users", AuthMcpScopes.UserRead, () => Task.FromResult(42));

        Assert.Equal(42, result);
        var message = Assert.Single(logs.Messages);
        Assert.Contains("tool=search_users", message);
        Assert.Contains("decision=allow", message);
        Assert.Contains("outcome=success", message);
        Assert.Contains("latency_ms=", message);
        Assert.Contains("sub=user-1", message);
        Assert.Contains("client_id=agent-client", message);
        Assert.Contains("agent_id=agent-1", message);
        Assert.Contains("act_sub=agent-sub", message);
        Assert.Contains("jti=jti-1", message);
    }

    [Fact]
    public async Task Missing_scope_logs_deny_and_rethrows()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "user-1"), new Claim("scope", "mcp.auth.role.read") }, "test"));
        var (accessor, logs) = AccessorOf(user);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            McpToolAudit.ExecuteAsync(accessor, "search_users", AuthMcpScopes.UserRead, () => Task.FromResult(1)));

        var message = Assert.Single(logs.Messages);
        Assert.Contains("decision=deny", message);
        Assert.Contains("outcome=error", message);
    }

    [Fact]
    public async Task Action_exception_logs_error_and_rethrows()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "user-1"), new Claim("scope", "mcp.auth.user.read") }, "test"));
        var (accessor, logs) = AccessorOf(user);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpToolAudit.ExecuteAsync<int>(accessor, "search_users", AuthMcpScopes.UserRead, () => throw new InvalidOperationException("boom")));

        var message = Assert.Single(logs.Messages);
        Assert.Contains("outcome=error", message);
        Assert.Contains("error=InvalidOperationException", message);
        Assert.DoesNotContain("boom", message);
    }

    [Fact]
    public void Audit_subject_parses_act_and_scopes()
    {
        Assert.Equal("agent-sub", McpAuditSubject.TryReadActSub("{\"sub\":\"agent-sub\"}"));
        Assert.Null(McpAuditSubject.TryReadActSub("not-json"));
        Assert.Null(McpAuditSubject.TryReadActSub("{\"sub\":123}"));
        var subject = McpAuditSubject.From(new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("scope", "openid profile mcp.auth.user.read"), new Claim("scope", "mcp.auth.user.read")
        }, "test")));
        Assert.Equal("openid profile mcp.auth.user.read", subject.Scopes);
    }
}
