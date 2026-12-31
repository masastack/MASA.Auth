// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Domain.Agents.Aggregates;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.EntityFrameworkCore;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Masa.Auth.EntityFrameworkCore.Tests;

public class AgentEntityMappingTests : IDisposable
{
    readonly SqliteConnection _connection;
    readonly AuthDbContext _dbContext;

    public AgentEntityMappingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        AuthDbContext.RegisterAssembly(typeof(AuthPostgreSqlDbContextFactory).Assembly);
        AuthDbContext.RegisterAssembly(typeof(Masa.Contrib.Authentication.OpenIdConnect.EFCore.PostgreSql.OpenIdConnectEFPostgreSql).Assembly);

        var optionsBuilder = new Microsoft.EntityFrameworkCore.MasaDbContextOptionsBuilder<AuthDbContext>();
        optionsBuilder.DbContextOptionsBuilder.UseSqlite(_connection);
        _dbContext = new AuthDbContext(optionsBuilder.MasaOptions);

        // 与 FilteredUniqueIndexTests 一致：全量 DDL 建表，仅剔除 IS4 DeviceFlowCodes 在测试模型下引用 IsDeleted 的历史索引语句
        var script = _dbContext.Database.GenerateCreateScript();
        var statements = script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !(s.Contains("CREATE", StringComparison.OrdinalIgnoreCase)
                          && s.Contains("INDEX", StringComparison.OrdinalIgnoreCase)
                          && s.Contains("DeviceFlowCodes", StringComparison.OrdinalIgnoreCase)
                          && s.Contains("IsDeleted", StringComparison.OrdinalIgnoreCase)));
        foreach (var sql in statements)
            _dbContext.Database.ExecuteSqlRaw(sql.Trim());
    }

    [Fact]
    public async Task Agent_with_roles_roundtrips_and_enforces_uniques()
    {
        var r1 = new Role("HR 角色一", "hr-role-1", null, true, 0, RoleTypes.Domain);
        var r2 = new Role("HR 角色二", "hr-role-2", null, true, 0, RoleTypes.Domain);
        await _dbContext.Set<Role>().AddRangeAsync(r1, r2);
        await _dbContext.SaveChangesAsync();

        var agent = new Agent("hr-bot-01", "HR 小助手", "desc", "", Guid.NewGuid(), null, "agent-hr-bot-01");
        agent.SetRoles(new List<Guid> { r1.Id, r2.Id });

        await _dbContext.Set<Agent>().AddAsync(agent);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var loaded = await _dbContext.Set<Agent>()
            .Include(a => a.Roles)
            .SingleAsync(a => a.Code == "hr-bot-01");
        Assert.Equal(2, loaded.Roles.Count);
        Assert.Contains(loaded.Roles, r => r.RoleId == r1.Id);
        Assert.Contains(loaded.Roles, r => r.RoleId == r2.Id);

        // 同一 Agent 重复绑定同一角色 → 过滤唯一索引拒绝
        await _dbContext.Set<AgentRole>().AddAsync(new AgentRole(loaded.Id, r1.Id));
        await Assert.ThrowsAsync<DbUpdateException>(() => _dbContext.SaveChangesAsync());
        _dbContext.ChangeTracker.Clear();

        // 唯一 Code 冲突拒绝
        var dup = new Agent("hr-bot-01", "另一个", "", "", Guid.NewGuid(), null, "agent-other");
        await _dbContext.Set<Agent>().AddAsync(dup);
        await Assert.ThrowsAsync<DbUpdateException>(() => _dbContext.SaveChangesAsync());
    }

    [Fact]
    public async Task ClientId_allows_multiple_nulls_but_enforces_non_null_uniqueness()
    {
        var a1 = new Agent("null-client-a", "A", "", "", Guid.NewGuid(), null, null);
        var a2 = new Agent("null-client-b", "B", "", "", Guid.NewGuid(), null, "  ");
        var a3 = new Agent("bound-client-a", "C", "", "", Guid.NewGuid(), null, "shared-client");
        await _dbContext.Set<Agent>().AddRangeAsync(a1, a2, a3);
        await _dbContext.SaveChangesAsync();

        Assert.Null(a1.ClientId);
        Assert.Null(a2.ClientId);

        var a4 = new Agent("bound-client-b", "D", "", "", Guid.NewGuid(), null, "shared-client");
        await _dbContext.Set<Agent>().AddAsync(a4);
        await Assert.ThrowsAsync<DbUpdateException>(() => _dbContext.SaveChangesAsync());
    }

    [Fact]
    public void Agent_model_maps_only_expected_two_tables_to_auth_schema()
    {
        var model = _dbContext.Model;
        foreach (var type in new[] { typeof(Agent), typeof(AgentRole) })
        {
            var et = model.FindEntityType(type)!;
            Assert.NotNull(et);
            Assert.Equal("auth", et.GetSchema());
        }

        Assert.Equal(2, model.GetEntityTypes().Count(e => e.ClrType.Namespace == typeof(Agent).Namespace));

        var agentEt = model.FindEntityType(typeof(Agent))!;
        Assert.True(agentEt.FindProperty(nameof(Agent.ClientId))!.IsNullable);
        var clientIndex = agentEt.GetIndexes().Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(Agent.ClientId));
        Assert.True(clientIndex.IsUnique);
        Assert.Contains("ClientId", clientIndex.GetFilter());
        Assert.Contains("IsDeleted", clientIndex.GetFilter());
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }
}
