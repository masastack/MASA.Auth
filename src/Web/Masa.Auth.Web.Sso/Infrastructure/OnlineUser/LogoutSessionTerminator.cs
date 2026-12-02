// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
// 为什么必须用别名：见 RefreshTokenGrantFilters（Masa 包的全局命名空间里有同名的 PersistedGrant 实体，裸写会绑错）
using GrantEntity = IdentityServer4.EntityFramework.Entities.PersistedGrant;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

/// <summary>
/// 用户主动登出时终止"这个浏览器会话"（sid 粒度），而不只是清掉门户 Cookie。
///
/// 只清 Cookie 的问题：同一浏览器里其他页签 / 其他应用手里的访问令牌和 refresh_token 仍然有效，
/// 用户以为已经退出了，实际上各应用还能继续用（ASVS 7.4.1：登出必须使该会话失效）。
///
/// 做法与 Admin 的"踢整个浏览器会话"同一套约定（只是在 SSO 进程内完成，没有走 Admin）：
/// ① 写 sid 水位线 → ② 按 (SubjectId, SessionId) 删除该会话的全部 grant（refresh_token、授权码、门户会话行……），
/// <see cref="OnlineUserConsts.UserConsentType"/> 不删（登出不撤销"记住授权"）。
/// 为什么不直接复用 Admin 的 UserKickDomainService：它在 Admin 服务里，SSO 只引用 Contracts 层的共享约定
/// （键名、TTL、水位线语义），所以这里把"写什么、删什么"按同一约定在 SSO 侧再做一遍。
///
/// 效果：这个浏览器会话签发的凭证在资源服务 / SSO 的下一次水位线检查（探测心跳，约 60 秒）内全部失效；
/// 同一用户在其他设备 / 其他浏览器的会话不受影响（不写 sub 水位线，也不删别的 sid 的行）。
/// </summary>
public interface ILogoutSessionTerminator
{
    /// <summary>
    /// 终止 <paramref name="sessionId"/> 对应的浏览器会话。必须在 <c>SignOutAsync</c> 之前调用（签出后取不到 sid）。
    /// 实现是尽力而为：每一步失败只记日志，不抛异常——登出本身不能被它阻断。
    /// </summary>
    Task TerminateAsync(string subjectId, string sessionId);
}

public class LogoutSessionTerminator : ILogoutSessionTerminator
{
    readonly IKickWatermarkWriter _watermarks;
    readonly PersistedGrantDbContext _grants;
    readonly ILogger<LogoutSessionTerminator> _logger;

    public LogoutSessionTerminator(
        IKickWatermarkWriter watermarks,
        PersistedGrantDbContext grants,
        ILogger<LogoutSessionTerminator> logger)
    {
        _watermarks = watermarks;
        _grants = grants;
        _logger = logger;
    }

    public async Task TerminateAsync(string subjectId, string sessionId)
    {
        if (string.IsNullOrEmpty(subjectId) || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        // 水位线先于删行（与 Admin 踢人同序）：水位线一写下，这个会话签发的访问令牌 / refresh 就已经判定为被踢，
        // 之后即便删行失败，凭证也不会再被接受；反过来先删行再写水位线，Redis 一旦失败，已签发的访问令牌要等自然过期。
        // 两步互相独立：Redis 不可用时仍然要删行（refresh_token 失效），数据库不可用时水位线仍然生效。
        try
        {
            await _watermarks.MarkSessionKickedAsync(sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to write the session kick watermark on logout for subject {SubjectId}; tokens issued by this browser session stay valid until they expire",
                subjectId);
        }

        try
        {
            var removed = await SessionGrants(_grants.PersistedGrants, subjectId, sessionId).ExecuteDeleteAsync();
            if (removed > 0)
            {
                _logger.LogInformation(
                    "Logout terminated browser session of subject {SubjectId}: removed {Count} grant(s)", subjectId, removed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to remove the grants of the logged-out browser session of subject {SubjectId}; refresh tokens stay valid until they expire",
                subjectId);
        }
    }

    /// <summary>
    /// 一个浏览器会话的全部 grant 行：同一 (SubjectId, SessionId) 下除 user_consent 之外的所有 Type
    /// （与 Admin <c>OnlineUserService.FilterForKick</c> 的"整个浏览器会话"口径一致；
    /// user_consent 本来就没有 SessionId，这里仍显式排除，不依赖这个巧合）。
    /// 纯查询构造，不执行；测试里直接对真实 EF（SQLite）执行，防止谓词与实体类型悄悄跑偏。
    /// </summary>
    public static IQueryable<GrantEntity> SessionGrants(IQueryable<GrantEntity> query, string subjectId, string sessionId)
        => query.Where(g => g.SubjectId == subjectId
                            && g.SessionId == sessionId
                            && g.Type != OnlineUserConsts.UserConsentType);
}
