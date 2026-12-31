// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.EntityFrameworkCore.PostgreSql.EntityConfigurations.Agents;

public class AgentRoleEntityTypeConfiguration : IEntityTypeConfiguration<AgentRole>
{
    public void Configure(EntityTypeBuilder<AgentRole> builder)
    {
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.AgentId, p.RoleId }).IsUnique().HasFilter("NOT \"IsDeleted\"");
        builder.HasOne(p => p.Agent).WithMany(a => a.Roles).HasForeignKey(p => p.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(p => p.Role).WithMany().HasForeignKey(p => p.RoleId).OnDelete(DeleteBehavior.Restrict);
    }
}
