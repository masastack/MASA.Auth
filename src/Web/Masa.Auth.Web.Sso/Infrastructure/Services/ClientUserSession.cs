// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.Services;

/// <summary>
/// Properties Items lost client_list key,do not know why, use redis replace.
/// </summary>
public class ClientUserSession : DefaultUserSession
{
    readonly IDistributedCacheClient _distributedCacheClient;

    public ClientUserSession(
        IHttpContextAccessor httpContextAccessor,
        IAuthenticationHandlerProvider handlers,
        IdentityServerOptions options,
        ISystemClock clock,
        ILogger<IUserSession> logger,
        IDistributedCacheClient distributedCacheClient) : base(httpContextAccessor, handlers, options, clock, logger)
    {
        _distributedCacheClient = distributedCacheClient;
    }

    public override async Task<IEnumerable<string>> GetClientListAsync()
    {
        var clientList = (await base.GetClientListAsync()).ToList();
        if (clientList.Any())
        {
            return clientList;
        }

        // 没有会话时 sessionId 为 null（Cookie 被踢人水位线拒绝 / 已过期 / 匿名），不能再拿它当缓存键。
        // 这不是边角情况：IS4 的 IdentityServerMiddleware 在响应开始（OnStarting）阶段、只要登出标志被置位，
        // 就会调用 GetLogoutNotificationContext() → 本方法。被踢浏览器的 Cookie 在每个请求的首次认证里就会被
        // SsoKickWatermark 拒绝并 SignOut（置位登出标志），这里若因 null 键抛异常，该请求会直接 500，
        // 且已写入的"删除 Cookie"响应头一并丢失——被踢的浏览器会对 SSO 的任何请求（含 endsession）反复报错。
        // 返回空列表即可：IS4 对空列表返回 null 通知上下文，不会发送 back-channel 登出。
        var sessionId = await GetSessionIdAsync();
        if (string.IsNullOrEmpty(sessionId))
        {
            return clientList;
        }

        var backUpClientList = await _distributedCacheClient.GetAsync<List<string>>(sessionId);
        return backUpClientList ?? clientList;
    }

    public override async Task AddClientIdAsync(string clientId)
    {
        var clientIds = (await GetClientListAsync()).ToList();
        if (!clientIds.Contains(clientId))
        {
            clientIds.Add(clientId);

            // 与 GetClientListAsync 同理：没有会话就没有可用的缓存键，也没有 Properties，只交给基类（它自带 null 保护）
            var sessionId = await GetSessionIdAsync();
            if (!string.IsNullOrEmpty(sessionId))
            {
                // 没有 Properties.ExpiresUtc 时退回 Cookie 最长寿命：与门户行、水位线 TTL 取同一个常量（OnlineUserConsts.SsoCookieMaxLifetime）
                await _distributedCacheClient.SetAsync(sessionId, clientIds,
                    Properties?.ExpiresUtc ?? DateTimeOffset.Now.Add(OnlineUserConsts.SsoCookieMaxLifetime));
            }

            await base.AddClientIdAsync(clientId);
        }
    }

    public override async Task RemoveSessionIdCookieAsync()
    {
        var sessionId = await GetSessionIdAsync();
        if (!string.IsNullOrEmpty(sessionId))
        {
            await _distributedCacheClient.RemoveAsync(sessionId);
        }
        await base.RemoveSessionIdCookieAsync();
    }
}
