// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.EntityFrameworkCore.SqlServer;

public class AuthSqlServerDbContextFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    public AuthDbContext CreateDbContext(string[] args)
    {
        AuthDbContext.RegisterAssembly(typeof(AuthSqlServerDbContextFactory).Assembly);
        var optionsBuilder = new MasaDbContextOptionsBuilder<AuthDbContext>();
        //设计时（dotnet ef）专用连接串：由当前终端的环境变量提供，禁止写入仓库
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                """
                未找到环境变量 ConnectionStrings__DefaultConnection，无法创建设计时 DbContext。
                该变量仅用于执行 dotnet ef 迁移命令时临时设置，值为 SQL Server 的 ADO.NET 连接串，例如：
                Server=localhost,1433;Database=auth_dev;User Id=<user>;Password=<password>;TrustServerCertificate=True
                PowerShell：$env:ConnectionStrings__DefaultConnection = "..."
                Bash：export ConnectionStrings__DefaultConnection="..."
                """);
        }
        optionsBuilder.UseSqlServer(connectionString, b => b.MigrationsAssembly("Masa.Auth.EntityFrameworkCore.SqlServer"));

        return new AuthDbContext(optionsBuilder.MasaOptions);
    }
}
