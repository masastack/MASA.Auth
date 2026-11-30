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
/// 只由用到 <c>I18n.T</c> 的测试调用 <see cref="EnsureInitialized"/>，不在程序集加载时全局生效。
/// </summary>
internal static class TestI18n
{
    static TestI18n()
    {
        var services = new ServiceCollection();
        services.AddSingleton(DispatchProxy.Create<II18n, KeyEchoI18nProxy>());
        services.AddSingleton<ILanguageProvider, EmptyLanguageProvider>();

        MasaApp.Build(services.BuildServiceProvider());
        RuntimeHelpers.RunClassConstructor(typeof(Masa.BuildingBlocks.Globalization.I18n.I18n).TypeHandle);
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
