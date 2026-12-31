// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Domain.Agents.Aggregates;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

public class AgentDomainModelTests
{
    [Fact]
    public void Code_format_and_owner_and_client_invariants_enforced()
    {
        Assert.True(Agent.IsValidCode("hr-assistant-01"));
        Assert.False(Agent.IsValidCode("HR_Assistant"));
        Assert.False(Agent.IsValidCode("中文编码"));

        Assert.Throws<ArgumentException>(() => new Agent("ok-code", "n", "", "", Guid.Empty, null, "client"));
        Assert.Throws<ArgumentException>(() => new Agent("bad_code", "n", "", "", Guid.NewGuid(), null, "client"));

        var agent = new Agent("ok-code", "助手", "", "", Guid.NewGuid(), null, "  ");
        Assert.Null(agent.ClientId); // ClientId 允许为空（纯权限档案）
        Assert.True(agent.Enabled);
        agent.Disable();
        Assert.False(agent.Enabled);
        agent.Enable();
        Assert.True(agent.Enabled);

        var newOwner = Guid.NewGuid();
        agent.TransferOwner(newOwner);
        Assert.Equal(newOwner, agent.OwnerId);
    }

    [Fact]
    public void Name_length_invariant_enforced()
    {
        Assert.Throws<ArgumentException>(() => new Agent("code-b", new string('名', 51), "", "", Guid.NewGuid(), null, "c"));

        var agent = new Agent("code-b", "ok", "", "", Guid.NewGuid(), null, "c");
        agent.Update("新名称", "desc", "avatar", null);
        Assert.Equal("新名称", agent.Name);
    }

    [Fact]
    public void SetRoles_deduplicates_and_replaces()
    {
        var agent = new Agent("code-a", "A", "", "", Guid.NewGuid(), null, "client-a");
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();

        agent.SetRoles(new List<Guid> { r1, r1, Guid.Empty, r2 });
        Assert.Equal(2, agent.Roles.Count);
        Assert.All(agent.Roles, r => Assert.Equal(agent.Id, r.AgentId));

        agent.SetRoles(new List<Guid> { r2 });
        Assert.Single(agent.Roles);
        Assert.Equal(r2, agent.Roles[0].RoleId);
    }
}
