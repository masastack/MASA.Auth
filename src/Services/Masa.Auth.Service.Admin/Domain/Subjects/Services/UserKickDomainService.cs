// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Service.Admin.Services;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Models.Enums;
using StackExchange.Redis;

namespace Masa.Auth.Service.Admin.Domain.Subjects.Services;

/// <summary>
/// 踢人编排（强制下线），Admin 端点与账号生命周期触发点（停用、删除、重置 / 找回密码等）共用。
/// 编排顺序：快照 → ①水位线 → ②Stream 通知 SSO 发 backchannel → ③删行。
/// 哪些行属于哪次踢人（<see cref="OnlineUserService.FilterForKick"/>）、写哪些 sid 水位线
/// （<see cref="OnlineUserService.GetWatermarkSessionIds"/>）、通知哪些客户端（<see cref="OnlineUserService.BuildKickTargets"/>）
/// 是纯函数，仍放在 <see cref="OnlineUserService"/> 里，这里只负责按顺序执行副作用。
/// 水位线语义见 <see cref="KickWatermark"/>。
/// 这里不写审计：管理员手动强制下线由端点记（操作人一定存在）；账号变更连带的下线是那些操作的后果，由它们自己的审计覆盖。
/// </summary>
public class UserKickDomainService : DomainService
{
    readonly AuthDbContext _dbContext;
    readonly IConnectionMultiplexer _mux;
    readonly ILogger<UserKickDomainService> _logger;

    public UserKickDomainService(
        AuthDbContext dbContext,
        IConnectionMultiplexer mux,
        ILogger<UserKickDomainService> logger)
    {
        _dbContext = dbContext;
        _mux = mux;
        _logger = logger;
    }

    /// <summary>
    /// 账号生命周期触发点（停用、删除、管理员重置 / 找回密码、LDAP 同步停用）用：踢该用户的全部会话。
    /// 主操作（改库）已经完成，踢人失败不能让它回滚或报错，所以这里吞掉异常、只记告警；
    /// 水位线或删行没做完时，管理员可以在在线用户页手动重踢（编排幂等，可重试）。
    /// </summary>
    public async Task KickAllBestEffortAsync(Guid userId)
    {
        try
        {
            await KickAsync(new KickOnlineUserModel(userId.ToString(), AllSessions: true));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to kick the sessions of user {UserId}; the sessions stay valid until they expire or an administrator kicks the user manually",
                userId);
        }
    }

    /// <summary>
    /// 强制下线：写水位线、Stream 通知 SSO 发 backchannel，最后删除会话行。
    /// 调用方负责鉴权；<paramref name="model"/> 必须是合法组合（<see cref="OnlineUserService.ValidateKick"/>），否则抛 <see cref="ArgumentException"/>。
    /// </summary>
    public async Task<KickOnlineUserResultDto> KickAsync(KickOnlineUserModel model)
    {
        var invalid = OnlineUserService.ValidateKick(model);
        if (invalid != null) throw new ArgumentException(invalid, nameof(model));

        // DB 与 Redis 无法放进同一事务，所以用顺序换可重试性：
        //   快照 → ①水位线 → ②Stream 通知 → ③删行（最后一步）。
        // Redis 两步都是幂等的，失败发生在删行之前时 DB 毫无变化，管理员直接重试即可完整重做；
        // 若反过来先删行，Redis 一旦失败，行已删除，重试时快照为空——sid 水位线与 backchannel 目标都无从重建，
        // 门户 Cookie 与客户端登出就永久丢了。删行失败（极少见）则 Redis 侧已生效，重试会补删并重发通知（客户端处理重复的 logout_token 天然幂等）。
        //
        // 快照用于通知目标及全踢清理。即使旧链在删除后才落库（正在进行的 refresh 晚一步写入新行），
        // 它沿用旧登录的 auth_time，早于下面写的水位线，也不能再用于续签。
        var grants = await OnlineUserService.FilterForKick(_dbContext.Set<PersistedGrant>(), model).AsNoTracking().ToListAsync();
        // 水位线 TTL 要读客户端的刷新令牌寿命，同样是读库，放在任何 Redis 写之前：它失败时 Redis 与 DB 都没有变化，可直接重试
        var watermarkTtl = await ResolveWatermarkTtlAsync();

        // 1. 水位线（Admin 同步写，cookie 拦截不依赖 SSO 在线）
        var db = _mux.GetDatabase();
        var kickedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        if (OnlineUserService.IsKickAll(model))
        {
            // 无条件写（即便没有匹配到任何行）：上线前登录的浏览器没有 sso_session 行，
            // sub 水位线是让这些旧 Cookie 失效的唯一手段。
            // 一个键覆盖该用户的全部旧登录：早于它签发的 Cookie / 访问令牌 / 授权码 / refresh_token 一并失效，
            // 此后重新登录得到的凭证晚于它，自然通过——不需要任何"重新绑定"（语义见 KickWatermark）。
            await db.StringSetAsync(OnlineUserConsts.KickedAtSubjectKey(model.SubjectId), kickedAtMs, watermarkTtl);
        }
        foreach (var sid in OnlineUserService.GetWatermarkSessionIds(model, grants))
        {
            await db.StringSetAsync(OnlineUserConsts.KickedAtSessionKey(sid), kickedAtMs,
                OnlineUserConsts.IsAppSession(sid) ? (TimeSpan?)null : watermarkTtl);
        }

        // A validated/in-flight grant may already be absent from the snapshot. The target
        // tuple is fully scoped, so persist its marker even on an empty snapshot or retry.
        if (!string.IsNullOrEmpty(model.SessionId) && !string.IsNullOrEmpty(model.ClientId))
        {
            await db.StringSetAsync(OnlineUserConsts.RevokedClientSessionKey(model.SubjectId, model.SessionId, model.ClientId),
                kickedAtMs, watermarkTtl);
        }

        // 2. Stream 通知 SSO 发 backchannel（SSO 不在线时消息滞留，恢复后补发）。
        // 按被删行的 sid 拆分目标：每个浏览器会话各发一次带 sid 的 logout_token，
        // 满足开启 BackChannelLogoutSessionRequired 的客户端（IS4 默认开启）对 sid 的强制要求
        var targets = OnlineUserService.BuildKickTargets(grants);
        var clientIds = targets.SelectMany(t => t.ClientIds).Distinct().ToList();
        if (targets.Count > 0)
        {
            var message = JsonSerializer.Serialize(new KickRequestMessage(model.SubjectId, targets, DateTime.UtcNow));
            await db.StreamAddAsync(
                OnlineUserConsts.KickRequestStream,
                "message",
                message,
                maxLength: OnlineUserConsts.KickRequestStreamMaxLength,
                useApproximateMaxLength: true);
        }

        // 3. 删行（AuthDbContext 与 SSO 同表，删行即生效——踢人后 refresh 返回 invalid_grant）
        var removal = OnlineUserService.FilterForKick(_dbContext.Set<PersistedGrant>(), model);
        var removedCount = 0;
        if (OnlineUserService.IsKickAll(model))
        {
            // 只删快照里的行，不按条件整体删：水位线写下之后才登录的新会话（auth_time 晚于水位线）不能被误删。
            foreach (var keys in grants.Select(g => g.Key).Chunk(1000))
                removedCount += await removal.Where(g => keys.Contains(g.Key)).ExecuteDeleteAsync();
        }
        else removedCount = await removal.ExecuteDeleteAsync();

        // RemovedGrants 是**删除的 grant 行数**，不等于界面上的"会话数"：包含已消费的轮换旧行
        // 与 authorization_code 等非会话行；也不含 user_consent（踢全部时保留）。
        // 为 0 不代表失败——水位线与通知仍然已生效（例如用户只有门户 Cookie 而没有任何 grant 行）。
        return new KickOnlineUserResultDto(removedCount, clientIds);
    }

    /// <summary>
    /// 水位线键的 TTL：不得短于任何还能被拿来续期的凭证——SSO Cookie 的最长寿命
    /// （<see cref="OnlineUserConsts.SsoCookieMaxLifetime"/>），以及库里客户端刷新令牌的绝对寿命。
    /// 取两者中较大的一个；有"滑动 + 绝对寿命 0"的客户端（IS4 里这样的刷新令牌永不过期）时返回 null，水位线不设 TTL。
    /// 刷新令牌寿命是各客户端在后台配置的，这里每次现读，不在代码里另存一份。
    /// 只看已启用且允许 offline_access 的客户端：其余客户端拿不到刷新令牌。
    /// </summary>
    async Task<TimeSpan?> ResolveWatermarkTtlAsync()
    {
        var refreshTokenPolicies = await _dbContext.Set<Client>().AsNoTracking()
            .Where(c => c.Enabled && c.AllowOfflineAccess)
            .Select(c => new { c.AbsoluteRefreshTokenLifetime, c.RefreshTokenExpiration })
            .ToListAsync();

        var neverExpires = refreshTokenPolicies.Any(c =>
            c.RefreshTokenExpiration == (int)TokenExpiration.Sliding && c.AbsoluteRefreshTokenLifetime == 0);
        if (neverExpires) return null;

        var longestRefreshToken = TimeSpan.FromSeconds(
            refreshTokenPolicies.Select(c => (long)c.AbsoluteRefreshTokenLifetime).DefaultIfEmpty(0).Max());
        return longestRefreshToken > OnlineUserConsts.SsoCookieMaxLifetime
            ? longestRefreshToken
            : OnlineUserConsts.SsoCookieMaxLifetime;
    }
}
