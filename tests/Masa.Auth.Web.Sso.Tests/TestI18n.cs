// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using System.Runtime.CompilerServices;
using Masa.BuildingBlocks.Data;
using Masa.BuildingBlocks.Globalization.I18n;
using Microsoft.Extensions.DependencyInjection;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 静态类 <c>I18n</c> 首次访问时从 <c>MasaApp</c> 取 <see cref="II18n"/> 并永久缓存；测试进程没有 Host，
/// 不先放入桩，之后每次访问都会失败，还会被校验器的 catch 吞成 <c>invalid_grant</c>。
/// 用到 <c>I18n.T</c> 的测试调用 <see cref="EnsureInitialized"/>；此外程序集加载时（<see cref="Initialize"/>）也会初始化一次——
/// 测试类并行执行而 <c>MasaApp</c> 是进程级静态：别的类的宿主（<c>AddMasaIdentity</c> / <c>AddAuthClient</c> 里的
/// <c>MasaApp.TrySetServiceCollection</c>、Masa 的 JSON 选项读取触发的根 ServiceProvider 重建）随时可能把根 ServiceProvider 换掉，
/// 若恰好换在 <c>I18n</c> 静态构造读取它的瞬间，<c>I18n</c> 会永久初始化失败（静态构造失败不可重试），整个类的用例全挂。
/// 加载阶段还没有任何测试在跑，在这里一次性初始化就没有竞争。
/// </summary>
internal static class TestI18n
{
    static TestI18n()
    {
        var services = new ServiceCollection();
        services.AddSingleton(DispatchProxy.Create<II18n, KeyEchoI18nProxy>());
        services.AddSingleton<ILanguageProvider, EmptyLanguageProvider>();

        // 占住 MasaApp 的服务集合再 Build()：之后别处的 TrySetServiceCollection 是空操作，根 ServiceProvider 即便被重建也是从这个集合建的
        MasaApp.SetServiceCollection(services);
        MasaApp.Build();
        RuntimeHelpers.RunClassConstructor(typeof(Masa.BuildingBlocks.Globalization.I18n.I18n).TypeHandle);
    }

    /// <summary>程序集加载时执行。失败不能让整个测试程序集加载失败：吞掉异常，需要 I18n 的测试经 <see cref="EnsureInitialized"/> 会重新抛出同一个失败。</summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        try
        {
            EnsureInitialized();
        }
        catch
        {
            // 见上
        }
    }

    internal static void EnsureInitialized() => RuntimeHelpers.RunClassConstructor(typeof(TestI18n).TypeHandle);

    sealed class EmptyLanguageProvider : ILanguageProvider
    {
        public IReadOnlyList<LanguageInfo> GetLanguages() => Array.Empty<LanguageInfo>();
    }
}

/// <summary><see cref="II18n"/> 桩：<c>T(...)</c> 与索引器返回 key 本身，其余成员返回默认值（DispatchProxy 要求公开的非密封类）。</summary>
public class KeyEchoI18nProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name is "T" or "get_Item")
            return args![0];

        var returnType = targetMethod.ReturnType;
        return returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
    }
}

/// <summary>空 Redis 连接桩：供自建轻量 DI 宿主的 UserProfileService 解析 IConnectionMultiplexer（测试不触发真实 Redis）。</summary>
internal static class TestRedis
{
    internal static StackExchange.Redis.IConnectionMultiplexer Create() =>
        DispatchProxy.Create<StackExchange.Redis.IConnectionMultiplexer, NoopRedisMuxProxy>();
}

public class NoopRedisMuxProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod == null) return null;
        if (targetMethod.ReturnType == typeof(Task)) return Task.CompletedTask;
        if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var t = targetMethod.ReturnType.GetGenericArguments()[0];
            var val = t.IsValueType ? Activator.CreateInstance(t) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, new[] { val });
        }
        if (targetMethod.ReturnType.IsInterface)
            return DispatchProxy.Create(targetMethod.ReturnType, typeof(NoopRedisMuxProxy));
        return null;
    }
}
