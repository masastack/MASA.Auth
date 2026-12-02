// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.Service.Admin.Application.Logs.Commands;
using Masa.Auth.Service.Admin.Domain.Subjects.Services;
using Masa.Auth.Service.Admin.Infrastructure;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities;
using Masa.BuildingBlocks.Caching;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 与 PG 部署一致的实体配置 + SQLite 内存库（与 EntityFrameworkCore.Tests 同一套建库方式）。
/// </summary>
internal sealed class SqliteAuthDb : IDisposable
{
    readonly SqliteConnection _connection;

    public AuthDbContext Context { get; }

    public SqliteAuthDb(params IInterceptor[] interceptors)
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        AuthDbContext.RegisterAssembly(typeof(Masa.Auth.EntityFrameworkCore.AuthPostgreSqlDbContextFactory).Assembly);
        AuthDbContext.RegisterAssembly(typeof(Masa.Contrib.Authentication.OpenIdConnect.EFCore.PostgreSql.OpenIdConnectEFPostgreSql).Assembly);

        var optionsBuilder = new MasaDbContextOptionsBuilder<AuthDbContext>();
        optionsBuilder.DbContextOptionsBuilder.UseSqlite(_connection).AddInterceptors(interceptors);
        Context = new AuthDbContext(optionsBuilder.MasaOptions);

        //DeviceFlowCodes 的唯一索引过滤器引用运行时才存在的 IsDeleted 影子属性，EnsureCreated 的 DDL 里要剔除（既有遗留问题，
        //生产走迁移不受影响；详见 EntityFrameworkCore.Tests）
        var script = Context.Database.GenerateCreateScript();
        var statements = script.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !(s.Contains("CREATE", StringComparison.OrdinalIgnoreCase)
                && s.Contains("INDEX", StringComparison.OrdinalIgnoreCase)
                && s.Contains("DeviceFlowCodes", StringComparison.OrdinalIgnoreCase)
                && s.Contains("IsDeleted", StringComparison.OrdinalIgnoreCase)));
        foreach (var statement in statements)
        {
            Context.Database.ExecuteSqlRaw(statement.Trim());
        }
    }

    /// <summary>同一个内存库上的另一个上下文（不带拦截器），用来模拟"另一个实例同时在写同一批行"。调用方负责释放。</summary>
    public AuthDbContext CreateSiblingContext()
    {
        var optionsBuilder = new MasaDbContextOptionsBuilder<AuthDbContext>();
        optionsBuilder.DbContextOptionsBuilder.UseSqlite(_connection);
        return new AuthDbContext(optionsBuilder.MasaOptions);
    }

    public void Dispose()
    {
        Context.Dispose();
        _connection.Dispose();
    }
}

/// <summary>
/// 不引入 Mock 库的接口桩：未显式处理的方法返回"已完成的空结果"，需要真实行为的方法通过 <see cref="Override"/> 提供。
/// </summary>
public class StubProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, (bool Handled, object? Result)>? Override { get; set; }

    public static T Create<T>(Func<MethodInfo, object?[]?, (bool Handled, object? Result)>? @override = null) where T : class
    {
        var proxy = Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Override = @override;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (Override != null)
        {
            var (handled, result) = Override(targetMethod!, args);
            if (handled) return result;
        }
        return DefaultFor(targetMethod!.ReturnType);
    }

    static object? DefaultFor(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type == typeof(ValueTask)) return default(ValueTask);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { MakeValue(inner) });
        }
        return MakeValue(type);
    }

    static object? MakeValue(Type type)
    {
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsInterface || type.IsAbstract) return null;
        try { return Activator.CreateInstance(type, true); } catch { return null; }
    }
}

/// <summary>踢人相关测试共用的小工具</summary>
internal static class KickTestKit
{
    static readonly DateTime GrantTime = new(2026, 11, 12, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 操作人解析桩：缓存里只有这一个用户（<see cref="OperaterProvider"/> 先查缓存，命中就不会碰 Staff 仓储，所以仓储传 null）。
    /// 其它用户 Id 查不到，模拟"缓存里没有操作人"。
    /// </summary>
    public static OperaterProvider OperaterProviderOf(Guid userId, string displayName)
    {
        var cache = StubProxy.Create<IDistributedCacheClient>((method, args) =>
        {
            if (method.Name != "GetAsync" || !method.IsGenericMethod)
            {
                return (false, null);
            }

            var valueType = method.ReturnType.GetGenericArguments()[0];
            var stored = valueType == typeof(UserModel) && (string)args![0]! == CacheKey.UserKey(userId)
                ? new UserModel { Id = userId, DisplayName = displayName }
                : null;
            return (true, typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(valueType).Invoke(null, new[] { stored }));
        });

        return new OperaterProvider(cache, null!);
    }

    /// <summary>事件总线桩：把发布的审计命令收集到 <paramref name="audits"/></summary>
    public static IEventBus CaptureAudits(List<AddOperationLogCommand> audits) =>
        StubProxy.Create<IEventBus>((method, args) =>
        {
            if (method.Name == "PublishAsync" && args![0] is AddOperationLogCommand command)
            {
                audits.Add(command);
            }

            return (false, null);
        });

    /// <summary>构造一行 PersistedGrant（Masa 实体属性为 private set，经反射赋值）</summary>
    public static PersistedGrant Grant(string subject, string key, string type, string client, string? sid)
    {
        var grant = new PersistedGrant();
        Set(grant, nameof(PersistedGrant.Key), key);
        Set(grant, nameof(PersistedGrant.Type), type);
        Set(grant, nameof(PersistedGrant.SubjectId), subject);
        Set(grant, nameof(PersistedGrant.ClientId), client);
        Set(grant, nameof(PersistedGrant.SessionId), sid);
        Set(grant, nameof(PersistedGrant.CreationTime), GrantTime);
        Set(grant, nameof(PersistedGrant.Expiration), GrantTime.AddDays(10));
        Set(grant, nameof(PersistedGrant.Data), "{}");
        return grant;
    }

    static void Set<T>(T target, string propertyName, object? value) where T : class =>
        typeof(T).GetProperty(propertyName)!.SetValue(target, value);
}

/// <summary>
/// 踢人用的 Redis 桩：记录 StringSet（水位线）与 StreamAdd（通知）的写入顺序，并在每次写入时快照某个用户的 grant 行数；
/// 可指定某一步失败。<see cref="NewKickService"/> 造出指向它的共享踢人服务（真实 AuthDbContext + 本桩）。
/// </summary>
internal sealed class RedisRecorder
{
    readonly SqliteAuthDb _db;
    readonly string _subject;

    public RedisRecorder(SqliteAuthDb db, string subject)
    {
        _db = db;
        _subject = subject;
    }

    public string? FailOn { get; init; }

    /// <summary>
    /// 每次 Redis 写入发生的那一刻（先于记录与失败注入）调用，用来抓取“踢人发生时”的数据库状态，
    /// 验证主操作（停用、改密、删除）在踢人之前已经落库。
    /// </summary>
    public Action? OnCall { get; set; }

    public List<string> Calls { get; } = new();
    public List<int> RowsAtCall { get; } = new();
    public List<string> StringSetKeys { get; } = new();
    public List<(string Key, string Value, TimeSpan? Expiry)> StringSetWrites { get; } = new();
    public List<string> StreamPayloads { get; } = new();

    public (bool Handled, object? Result) Handle(MethodInfo method, object?[]? args)
    {
        if (method.Name is not ("StringSetAsync" or "StreamAddAsync"))
        {
            return (false, null);
        }

        OnCall?.Invoke();
        Calls.Add(method.Name);
        RowsAtCall.Add(_db.Context.Set<PersistedGrant>().AsNoTracking().Count(g => g.SubjectId == _subject));

        if (method.Name == FailOn)
        {
            var error = new InvalidOperationException("simulated redis failure");
            return (true, method.ReturnType == typeof(Task<bool>)
                ? Task.FromException<bool>(error)
                : Task.FromException<RedisValue>(error));
        }

        if (method.Name == "StringSetAsync")
        {
            StringSetKeys.Add(args![0]!.ToString()!);
            StringSetWrites.Add((args[0]!.ToString()!, args[1]!.ToString()!, (TimeSpan?)args[2]));
        }
        else
        {
            StreamPayloads.Add(args![2]!.ToString()!);
        }
        return (false, null);
    }

    /// <summary>
    /// 权限校验已移到 [MasaAuthorize]（由框架在进入处理方法之前完成），踢人服务本身不再查权限，也不写审计（审计在端点）。
    /// </summary>
    public UserKickDomainService NewKickService(ILogger<UserKickDomainService>? logger = null)
    {
        var database = StubProxy.Create<IDatabase>(Handle);
        var mux = StubProxy.Create<IConnectionMultiplexer>((method, _) =>
            method.Name == "GetDatabase" ? (true, database) : (false, null));

        return new UserKickDomainService(
            _db.Context, mux, logger ?? NullLogger<UserKickDomainService>.Instance);
    }
}
