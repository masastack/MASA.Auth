// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.EntityFrameworkCore.PostgreSql.EntityConfigurations.Agents;

public class AgentEntityTypeConfiguration : IEntityTypeConfiguration<Agent>
{
    public void Configure(EntityTypeBuilder<Agent> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Code).HasMaxLength(64).IsRequired();
        builder.HasIndex(p => p.Code).IsUnique().HasFilter("NOT \"IsDeleted\"");
        builder.Property(p => p.Name).HasMaxLength(128).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(512).IsRequired();
        builder.Property(p => p.Avatar).HasMaxLength(512).IsRequired();
        builder.Property(p => p.ClientId).HasMaxLength(200);
        builder.HasIndex(p => p.ClientId).IsUnique().HasFilter("\"ClientId\" IS NOT NULL AND NOT \"IsDeleted\"");
        builder.HasIndex(p => p.OwnerId);
        builder.HasIndex(p => p.OwnerTeamId);
    }
}
