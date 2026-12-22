// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Contrib.Authentication.OpenIdConnect.EFCore.PostgreSql;

namespace Masa.Auth.EntityFrameworkCore;

public class AuthPostgreSqlDbContextFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    public AuthDbContext CreateDbContext(string[] args)
    {
        AuthDbContext.RegisterAssembly(typeof(AuthPostgreSqlDbContextFactory).Assembly);
        AuthDbContext.RegisterAssembly(typeof(OpenIdConnectEFPostgreSql).Assembly);
        var optionsBuilder = new MasaDbContextOptionsBuilder<AuthDbContext>();
        //设计时（dotnet ef）专用连接串：由当前终端的环境变量提供，禁止写入仓库
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                """
                未找到环境变量 ConnectionStrings__DefaultConnection，无法创建设计时 DbContext。
                该变量仅用于执行 dotnet ef 迁移命令时临时设置，值为 PostgreSQL 的 ADO.NET 连接串，例如：
                Host=localhost;Port=5432;Database=auth_dev;Username=<user>;Password=<password>
                PowerShell：$env:ConnectionStrings__DefaultConnection = "..."
                Bash：export ConnectionStrings__DefaultConnection="..."
                """);
        }
        optionsBuilder.UseNpgsql(connectionString, b => b.MigrationsAssembly("Masa.Auth.EntityFrameworkCore.PostgreSql"));

        return new AuthDbContext(optionsBuilder.MasaOptions);
    }
}
