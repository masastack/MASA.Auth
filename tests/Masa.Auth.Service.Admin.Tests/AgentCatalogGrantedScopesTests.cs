// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Domain.Agents.Aggregates;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Domain.Agents.Services;
using Masa.Auth.Service.Admin.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;
using PermissionTypes = Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum.PermissionTypes;
using RoleTypes = Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum.RoleTypes;
using Role = Masa.Auth.Domain.Permissions.Aggregates.Role;

namespace Masa.Auth.Service.Admin.Tests;

public class AgentCatalogGrantedScopesTests
{
    class HashDbProxy : DispatchProxy
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            if (targetMethod.Name == "HashGetAllAsync")
            {
                lock (Store)
                    return Task.FromResult(Store.Select(kv => new HashEntry(kv.Key, kv.Value)).ToArray());
            }

            if (targetMethod.Name == "HashSetAsync")
            {
                lock (Store)
                {
                    if (args != null)
                    {
                        foreach (var a in args)
                        {
                            if (a is HashEntry[] arr)
                                foreach (var entry in arr) Store[entry.Name.ToString()] = entry.Value.ToString();
                        }
                        // 单 field 重载 HashSetAsync(key, field, value, ...)：args[1] 与 args[2] 是 RedisValue
                        if (args.Length >= 3 && args[1] is RedisValue singleField && args[2] is RedisValue singleValue
                            && args[1] is not RedisValue[])
                        {
                            Store[singleField.ToString()] = singleValue.ToString();
                        }
                    }
                }
                return CompletedDefault(targetMethod.ReturnType);
            }

            if (targetMethod.Name == "HashDeleteAsync")
            {
                long removed = 0;
                lock (Store)
                {
                    if (args is { Length: > 1 } && args[1] is RedisValue[] values)
                        foreach (var v in values) if (Store.Remove(v.ToString())) removed++;
                    else if (args is { Length: > 1 } && args[1] is RedisValue single)
                        if (Store.Remove(single.ToString())) removed = 1;
                }
                return targetMethod.ReturnType == typeof(Task<bool>)
                    ? Task.FromResult(removed > 0)
                    : (object)Task.FromResult(removed);
            }

            return CompletedDefault(targetMethod.ReturnType);
        }

        static object? CompletedDefault(Type t)
        {
            if (t == typeof(Task)) return Task.CompletedTask;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = t.GetGenericArguments()[0];
                var v = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(inner).Invoke(null, new[] { v });
            }
            return null;
        }
    }

    sealed class StubPermissionEvaluator : IMcpPermissionEvaluator
    {
        public Dictionary<Guid, List<string>> ScopesByAgent { get; set; } = new();
        public bool ThrowOnEval { get; set; }

        public Task<McpPermissionDecision> CheckAsync(string appId, string? sub, string? agentId, string requiredScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(McpPermissionDecision.Allow);

        public Task<IReadOnlyDictionary<Guid, List<string>>> GetAgentScopeCodesAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken cancellationToken = default)
        {
            if (ThrowOnEval) throw new InvalidOperationException("simulated permission query failure");
            var result = agentIds.ToDictionary(id => id, id => ScopesByAgent.TryGetValue(id, out var s) ? new List<string>(s) : new List<string>());
            return Task.FromResult<IReadOnlyDictionary<Guid, List<string>>>(result);
        }
    }

    sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + (exception != null ? " EX=" + exception.GetType().Name + ":" + exception.Message : ""));
    }

    class MuxDbProxy : DispatchProxy
    {
        public IDatabase? Db;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase) ? Db : null;
    }

    [Fact]
    public async Task UpsertAndRebuild_write_GrantedScopes_into_redis_catalog_entry()
    {
        using var sqlite = new SqliteAuthDb();
        var db = sqlite.Context;
        var role = new Role("AgentR2", "agent.r2", "", true, 0, RoleTypes.Domain);
        var agent = new Agent("catalog-bot2", "CatalogBot2", "", "", Guid.NewGuid(), null, "catalog-bot2-client");
        agent.SetRoles(new[] { role.Id });
        db.Set<Role>().Add(role);
        db.Set<Agent>().Add(agent);
        await db.SaveChangesAsync();

        var hashProxy = DispatchProxy.Create<IDatabase, HashDbProxy>();
        var hashStore = (HashDbProxy)(object)hashProxy;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, MuxDbProxy>();
        ((MuxDbProxy)(object)mux).Db = hashProxy;

        var evaluator = new StubPermissionEvaluator
        {
            ScopesByAgent = new Dictionary<Guid, List<string>> { [agent.Id] = new List<string> { "biz.read", "biz.write" } }
        };
        var service = new AgentCatalogSyncService(db, mux, NullLogger<AgentCatalogSyncService>.Instance, evaluator);

        await service.UpsertAsync(agent);
        var entry = AgentCatalogSerializer.Deserialize(hashStore.Store[agent.ClientId!])!;
        Assert.Equal(new[] { "biz.read", "biz.write" }, entry.GrantedScopes);

        // 角色权限收回后全量对账收敛为空列表
        evaluator.ScopesByAgent[agent.Id] = new List<string>();
        await service.RebuildAllAsync();
        entry = AgentCatalogSerializer.Deserialize(hashStore.Store[agent.ClientId!])!;
        Assert.Empty(entry.GrantedScopes);
    }

    [Fact]
    public async Task Refresh_failure_removes_agent_redis_field_fail_closed_and_next_rebuild_restores()
    {
        using var sqlite = new SqliteAuthDb();
        var db = sqlite.Context;
        var role = new Role("AgentR3", "agent.r3", "", true, 0, RoleTypes.Domain);
        var perm = new Permission(Guid.NewGuid(), "Sys", "biz-service", "读", "biz.read", "", "", 1, PermissionTypes.Api);
        role.BindPermissions(new List<SubjectPermissionRelationDto> { new(perm.Id, true) });
        var agent = new Agent("catalog-bot3", "CatalogBot3", "", "", Guid.NewGuid(), null, "catalog-bot3-client");
        agent.SetRoles(new[] { role.Id });
        db.Set<Permission>().Add(perm);
        db.Set<Role>().Add(role);
        db.Set<Agent>().Add(agent);
        db.Set<AgentRole>().Add(new AgentRole(agent.Id, role.Id));
        await db.SaveChangesAsync();

        var hashProxy = DispatchProxy.Create<IDatabase, HashDbProxy>();
        var hashStore = (HashDbProxy)(object)hashProxy;
        var mux = DispatchProxy.Create<IConnectionMultiplexer, MuxDbProxy>();
        ((MuxDbProxy)(object)mux).Db = hashProxy;

        var evaluator = new StubPermissionEvaluator
        {
            ScopesByAgent = new Dictionary<Guid, List<string>> { [agent.Id] = new List<string> { "biz.read" } }
        };
        var logger = new ListLogger<AgentCatalogSyncService>();
        var service = new AgentCatalogSyncService(db, mux, logger, evaluator);
        await service.RebuildAllAsync();
        Assert.True(hashStore.Store.ContainsKey(agent.ClientId!));

        // 权限缩减触发按角色刷新：GrantedScopes 立即收敛为空
        evaluator.ScopesByAgent[agent.Id] = new List<string>();
        await service.RefreshByRolesSafeAsync(new[] { role.Id });
        Assert.Empty(AgentCatalogSerializer.Deserialize(hashStore.Store[agent.ClientId!])!.GrantedScopes);
        Assert.Empty(logger.Messages); // 正常路径无异常日志

        await service.RefreshByPermissionsSafeAsync(new[] { perm.Id });
        Assert.True(hashStore.Store.ContainsKey(agent.ClientId!));
        Assert.Empty(AgentCatalogSerializer.Deserialize(hashStore.Store[agent.ClientId!])!.GrantedScopes);

        // 权限查询异常 → fail-closed 删除该 Agent 的 Redis 目录项（SSO 查不到即拒签 OBO）
        evaluator.ScopesByAgent[agent.Id] = new List<string> { "biz.read" };
        await service.RebuildAllAsync();
        Assert.True(hashStore.Store.ContainsKey(agent.ClientId!));

        evaluator.ThrowOnEval = true;
        await service.RefreshByPermissionsSafeAsync(new[] { perm.Id });
        Assert.False(hashStore.Store.ContainsKey(agent.ClientId!), "Failed refresh must remove catalog field for fail-closed");

        // 恢复后对账重建回来
        evaluator.ThrowOnEval = false;
        await service.RebuildAllAsync();
        Assert.True(hashStore.Store.ContainsKey(agent.ClientId!));
        Assert.Equal(new[] { "biz.read" }, AgentCatalogSerializer.Deserialize(hashStore.Store[agent.ClientId!])!.GrantedScopes);
    }
}
