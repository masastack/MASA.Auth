// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// OnlineUserConsts 里互相依赖的取值不变量。这些值分散在 Admin / SSO 两个进程里使用，
/// 靠注释"对齐"很容易漂移，这里把依赖关系固化成测试。
/// 与 IS4 常量的对照在 Masa.Auth.EntityFrameworkCore.Tests（该项目才引用 IS4）。
/// </summary>
public class OnlineUserConstsTests
{
    // Cookie / 门户行 / 水位线三个时长的联动不在这个文件：它们是 OnlineUserConsts 里同一处常量（SsoCookieMaxLifetime）
    // 与库里客户端寿命推导出来的，见 SessionLifetimeTests

    [Fact]
    public void PortalRowColumns_FitPersistedGrantColumnLimits()
    {
        // auth.PersistedGrant: Key(200) / Type(50) / SessionId(100) / SubjectId(200)
        Assert.True(OnlineUserConsts.PortalSessionType.Length <= 50);

        // 最坏情况：Guid 格式的 SubjectId(36) + 100 字符的 SessionId 上限
        var worstCaseKey = $"{OnlineUserConsts.PortalSessionKeyPrefix}{new string('s', 36)}:{new string('x', 100)}";
        Assert.True(worstCaseKey.Length <= 200, $"portal row key may overflow Key(200): {worstCaseKey.Length}");
    }

    [Fact]
    public void WatermarkKeys_DoNotCollideBetweenSubjectAndSession()
    {
        // 同一个字符串既当 subjectId 又当 sessionId 时，两类水位线键也必须不同
        Assert.NotEqual(OnlineUserConsts.KickedAtSubjectKey("x"), OnlineUserConsts.KickedAtSessionKey("x"));
        Assert.StartsWith(OnlineUserConsts.KickedAtKeyPrefix, OnlineUserConsts.KickedAtSubjectKey("x"));
        Assert.StartsWith(OnlineUserConsts.KickedAtKeyPrefix, OnlineUserConsts.KickedAtSessionKey("x"));
    }
}
