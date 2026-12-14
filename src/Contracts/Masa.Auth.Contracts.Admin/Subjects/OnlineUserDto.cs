// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Subjects;

/// <summary>
/// 在线用户（按用户分组，每个用户下挂会话明细）。
/// 会话事实源 = auth.PersistedGrant：客户端会话 = 未过期未消费的 refresh_token 行；
/// 门户会话 = Type 为 sso_session 的自写行（见 OnlineUserConsts）。
/// 用户名下只要还有存活会话就会出现在列表里，**不再区分"在线/离线"**：续期时间只是近似的活跃信号，
/// 据此硬判状态会误导（一直在用的用户被标成离线）。需要看活跃度请读会话的 <see cref="UserSessionDto.LastRenewedAt"/>，
/// 列表按它倒序（最近续期者在前）。
/// </summary>
public record OnlineUserDto(
    Guid UserId,
    string Account,
    string DisplayName,
    string Avatar,
    /// <summary>
    /// 会话数：**会话组数**，即浏览器会话（SessionId，sid）与 App 登录（app: sid）的去重个数，
    /// 与界面「浏览器会话 (n) / App 会话 (n)」两个分组头之和一致。
    /// 不等于 <see cref="Sessions"/> 的行数：同一 sid 下门户行与每个客户端各占一行，所以一次登录进入
    /// N 个客户端时这里是 1、明细是 N + 1。也不等于踢人返回的 RemovedGrants（那是 grant 行数）。
    /// </summary>
    int SessionCount,
    List<UserSessionDto> Sessions);

/// <summary>
/// Web 按浏览器 sid 和客户端区分，App 每次独立登录有自己的稳定 sid。
/// </summary>
public record UserSessionDto(
    string SessionId,
    string ClientId,
    string ClientName,
    ClientTypes ClientType,
    string Channel,
    /// <summary>会话起点：组内 MIN(CreationTime)。IS4 轮换续期复用同一个 RefreshToken 对象、
    /// 落库时沿用原 CreationTime，因此同一续期链上所有行的 CreationTime 恒等于登录时刻——
    /// 这个值就是"本次登录时间"，同族内恒定，不是"窗口起点"。</summary>
    DateTime LoginTime,
    /// <summary>最近一次续期时刻：组内 MAX(COALESCE(ConsumedTime, CreationTime))。
    /// IS4 每次 refresh_token 轮换都会给旧行写 ConsumedTime（= 轮换时刻），所以已消费行才是活跃信号；
    /// 从未续期的会话退化为 CreationTime（即登录时刻）。
    /// 注意这不是"最近操作时刻"：误差上界约等于客户端的 AccessTokenLifetime（默认 1 小时）。
    /// 纯门户行（sso_session）只有登录时刻，不随门户活动刷新；RefreshTokenUsage=ReUse 的客户端不轮换，同样只有登录时刻。</summary>
    DateTime LastRenewedAt,
    /// <summary>门户会话行（PersistedGrant.Type 为 sso_session）：SSO 自写，ClientId 只是占位值、不对应真实客户端。
    /// 踢这一行 = 删门户会话行并写 sid 水位线，等于踢掉该浏览器的 SSO 登录态。
    /// 识别门户行请读这个字段，不要比较 ClientId（占位值不是契约）。默认 false 以兼容未带该字段的旧载荷。</summary>
    bool IsPortal = false)
{
    /// <summary>设备标签（如 <c>Chrome · Windows</c>），来自 PersistedGrant.Description 里 <c>masa-device:</c> 之后、<c>|</c> 之前的部分；无法识别时为 null。</summary>
    public string? DeviceSummary { get; init; }

    /// <summary>
    /// 登录时刻的来源 IP，来自 PersistedGrant.Description 里最后一个 <c>|</c> 之后的部分；存量行（此前只写标签）和没有记录到 IP 的会话为 null。
    /// 记录的是**登录时刻**的值，refresh_token 续期不更新；会话行被删（登出、踢人、过期清理）后随之消失，不另行留存。
    /// 取到的是真实客户端地址还是网关地址，取决于网关是否追加 / 覆盖 X-Forwarded-For 以及 SSO 的可信代理配置（见 docs/sso-online-user-kick.md）。
    /// 这是个人信息：在线用户列表与会话接口都要求"查看在线用户"权限（api.online-user.view），只有被授予该权限的用户能读到。
    /// init 属性且可空：旧载荷（没有该字段）照常反序列化。
    /// </summary>
    public string? LoginIp { get; init; }
}

/// <summary>
/// 单踢指定会话；全踢必须显式指定 AllSessions，不能省略目标来触发。
/// </summary>
public record KickOnlineUserModel(
    string SubjectId,
    string? SessionId = null,
    string? ClientId = null,
    bool AllSessions = false);

public class GetOnlineUsersDto : Pagination<GetOnlineUsersDto>
{
    public string? Search { get; set; }
}

/// <summary>
/// Admin → SSO 的踢人通知载荷（Redis Stream 消息体）。
/// 通知按 <see cref="KickTarget"/> 拆分：每个被踢的浏览器会话（sid）各发一次 backchannel，
/// 让 logout_token 携带 sid——开启 BackChannelLogoutSessionRequired 的客户端（IS4 默认开启）
/// 要求必须有 sid，否则 IS4 会抛 "Client requires SessionId"。
/// </summary>
public record KickRequestMessage(
    string SubjectId,
    List<KickTarget> Targets,
    DateTime KickedAtUtc);

/// <summary>
/// 一次 backchannel 通知的目标。SessionId 非空 = 某个浏览器会话下涉及的客户端；
/// SessionId 为空 = 无浏览器会话的 App 登录（token-only 流）涉及的客户端，logout_token 仅带 sub，
/// 要求 sid 的客户端会被跳过（无法满足其协议要求）。
/// </summary>
public record KickTarget(string? SessionId, List<string> ClientIds);

/// <summary>踢人结果</summary>
public record KickOnlineUserResultDto(
    /// <summary>删除的 grant **行数**（含已消费的轮换旧行与 authorization_code 等非会话行，
    /// 不含 user_consent）。不等于界面上的会话数，为 0 也不代表失败——水位线与 backchannel 通知仍已生效。</summary>
    int RemovedGrants,
    List<string> ClientIds);
