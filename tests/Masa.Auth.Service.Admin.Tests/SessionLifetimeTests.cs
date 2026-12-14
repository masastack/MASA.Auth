// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 会话寿命：门户 Cookie 的最长寿命，以及由它推导的门户行寿命与水位线 TTL 下限。
/// 这个值在 Admin / SSO 两个进程里使用，靠注释"对齐"很容易漂移，这里把依赖关系固化成测试。
/// 令牌（访问令牌、刷新令牌）的寿命在库里按客户端配置，不在这里，水位线 TTL 的推导见 OnlineUserKickFlowTests。
/// </summary>
public class SessionLifetimeTests
{
    [Fact]
    public void The_cookie_lifetime_is_the_historical_thirty_days()
    {
        // 常量就是这套系统一直以来的实际行为：升级后没有任何行为变化
        Assert.Equal(TimeSpan.FromDays(30), OnlineUserConsts.SsoCookieMaxLifetime);
    }

    [Fact]
    public void PortalSessionLifetime_FollowsTheCookie()
    {
        // 门户行代表浏览器会话，寿命随 Cookie：不能比 Cookie 活得更久，也不该更短
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, OnlineUserConsts.PortalSessionLifetime);
    }

    [Fact]
    public void The_cookie_lifetime_is_positive()
    {
        // 会被当成 Redis TTL 与 Cookie 的 ExpiresUtc 用：0 或负数会让水位线立刻过期（被踢的 Cookie 复活）
        Assert.True(OnlineUserConsts.SsoCookieMaxLifetime > TimeSpan.Zero);
    }
}
