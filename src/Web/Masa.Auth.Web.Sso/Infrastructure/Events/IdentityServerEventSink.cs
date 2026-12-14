// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;

namespace Masa.Auth.Web.Sso.Infrastructure.Events;

/// <summary>
/// 门户会话落库：登录成功时在 auth.PersistedGrant 写一行 Type="sso_session"（Key 前缀
/// sso-session:，见 OnlineUserConsts），作为"直登门户 / 未开
/// offline_access 客户端"用户在 Admin 在线列表的可见性来源。
/// IS4 的 StoreAsync 天然按 Key upsert，重复触发（如同 sid 重认证）不会主键冲突。
/// ROPC 等 token-only 登录没有浏览器会话（sid 为空），不写门户行——它们的会话
/// 由 refresh_token 行承载。
/// 门户行的删除：主动登出时由 LogoutSessionTerminator 随整个浏览器会话的 grant 一并按 (sub, sid) 删除；
/// 踢人由 Admin 直接删行；其他登出路径（如 front-channel）留下的行由 Expiration + TokenCleanup 兜底清理。
/// </summary>
public class IdentityServerEventSink : IEventSink
{
    readonly ILogger<IdentityServerEventSink> _logger;
    readonly IUserSession _userSession;
    readonly IPersistedGrantStore _persistedGrantStore;
    readonly IHttpContextAccessor? _http;

    public IdentityServerEventSink(
        ILogger<IdentityServerEventSink> logger,
        IUserSession userSession,
        IPersistedGrantStore persistedGrantStore,
        IHttpContextAccessor? http = null)
    {
        _logger = logger;
        _userSession = userSession;
        _persistedGrantStore = persistedGrantStore;
        _http = http;
    }

    public async Task PersistAsync(Event evt)
    {
        if (evt.EventType == EventTypes.Success ||
            evt.EventType == EventTypes.Information)
        {
            _logger.LogInformation("{Name} ({Id}), Details: {@details}",
                evt.Name,
                evt.Id,
                evt);

            if (evt.Id == EventIds.UserLoginSuccess && evt is UserLoginSuccessEvent { Endpoint: "UI" } login)
            {
                try
                {
                    var sessionId = await _userSession.GetSessionIdAsync();
                    if (!string.IsNullOrEmpty(sessionId))
                    {
                        var now = DateTime.UtcNow;
                        await _persistedGrantStore.StoreAsync(new IdentityServer4.Models.PersistedGrant
                        {
                            Key = $"{OnlineUserConsts.PortalSessionKeyPrefix}{login.SubjectId}:{sessionId}",
                            Type = OnlineUserConsts.PortalSessionType,
                            SubjectId = login.SubjectId,
                            // ClientId 列非空，而门户行没有"客户端"：这里填行类型本身，而不是另造一个名字。
                            // 它不会和任何真实 ClientId 撞名（按 ClientId 清理 grant 时不会误伤门户行）；
                            // 识别门户行一律看 Type，不要读这一列
                            ClientId = OnlineUserConsts.PortalSessionType,
                            SessionId = sessionId,
                            CreationTime = now,
                            // 设备标签 + 登录时刻的来源 IP（同一行 Description，格式见 DeviceDescription）；
                            // 同 sid 下各客户端的会话明细都从这一行取设备信息。门户行在重新认证时按 Key upsert，IP 随之更新
                            Description = OnlineUser.LoginDevice.Description(
                                _http?.HttpContext?.Request.Headers.UserAgent.ToString(),
                                _http?.HttpContext?.Connection.RemoteIpAddress),
                            // 服务器无法感知浏览器会话 Cookie 的实际生命周期（"记住我"的最长寿命 /
                            // 会话 Cookie 随浏览器关闭失效），统一按 Cookie 最长寿命（OnlineUserConsts.SsoCookieMaxLifetime）给 TTL；
                            // 关闭浏览器未登出的行会留到 TTL 到期，期间在 Admin 列表里表现为"仍有存活会话"（可被踢）
                            Expiration = now.Add(OnlineUserConsts.PortalSessionLifetime),
                            // Data 列非空；门户行没有需要持久化的负载
                            Data = "{}"
                        });
                    }
                }
                catch (Exception ex)
                {
                    // 门户行写入失败只影响列表可见性，不阻断登录流程
                    _logger.LogError(ex, "Failed to store sso_session row for subject {SubjectId}", login.SubjectId);
                }
            }
        }
        else
        {
            _logger.LogError("{Name} ({Id}), Details: {@details}",
                evt.Name,
                evt.Id,
                evt);
        }
    }
}
