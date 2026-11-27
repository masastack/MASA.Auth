// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

namespace Masa.Auth.Web.Sso.Infrastructure.Services;

public class UserProfileService : IProfileService
{
    readonly IAuthClient _authClient;
    readonly IHttpContextAccessor _httpContextAccessor;
    readonly IKickWatermarkReader _kickWatermarkReader;
    readonly ILogger<UserProfileService> _logger;

    public UserProfileService(
        IAuthClient authClient,
        IHttpContextAccessor httpContextAccessor,
        IKickWatermarkReader kickWatermarkReader,
        ILogger<UserProfileService> logger)
    {
        _authClient = authClient;
        _httpContextAccessor = httpContextAccessor;
        _kickWatermarkReader = kickWatermarkReader;
        _logger = logger;
    }

    public async Task GetProfileDataAsync(ProfileDataRequestContext context)
    {
        var claims = context.Subject.Claims.ToList();
        context.IssuedClaims.AddRange(claims);

        //ClaimsProviderAccessToken
        //if (context.Caller == "ClaimsProviderIdentityToken" || context.Caller == "UserInfoEndpoint")
        {
            var subjectId = context.Subject.Claims.FirstOrDefault(c => c.Type == IdentityClaimConsts.USER_ID);
            if (subjectId != null && Guid.TryParse(subjectId.Value, out var userId))
            {
                var claimValues = await _authClient.UserService.GetClaimValuesAsync(userId);
                foreach (var claimValue in claimValues)
                {
                    if (claimValue.Key == KickWatermark.GenerationClaim) continue;
                    AddOrUpdateClaims(context.IssuedClaims, new Claim(claimValue.Key, claimValue.Value), x => x.Type == claimValue.Key);
                }

                await AddThirdPartyClaimsAsync(context, userId);
            }
        }
    }

    /// <summary>
    /// IS4 用它判断"该用户的这个令牌是否仍被允许使用"。这里只接入一件事：Admin 踢人写下的水位线。
    ///
    /// 只在 <see cref="IdentityServerConstants.ProfileIsActiveCallers.AccessTokenValidation"/> 时检查：
    /// <c>ITokenValidator.ValidateAccessTokenAsync</c> 校验 JWT 访问令牌成功后会回调这里
    /// （<c>/connect/userinfo</c> 与 <c>/connect/introspect</c> 都经过它，token-exchange 校验
    /// actor_token 也是）。命中则 IS4 把该令牌判为 <c>invalid_token</c>。
    /// 其它 caller（authorize、refresh、授权码、用户名密码）保持放行，不碰登录与续期流程：
    /// 被踢的会话 refresh 行早已被 Admin 删除，续期天然 invalid_grant；浏览器 Cookie 由 SsoKickWatermark 拒绝。
    ///
    /// 前端"我是否被踢"的探测心跳走 <c>GET /session/status</c>（SessionStatusController，本钩子的薄封装）：
    /// <c>200 + active:true</c> = 仍在线；<c>active:false + invalid_token</c> = 被踢（前端据此本地登出）；
    /// <c>expired_token</c> = 令牌自然过期，不算被踢（前端等下个周期拿到续期后的令牌再探测）。探测不走 <c>/connect/userinfo</c>——userinfo 每次
    /// 都会经 <c>GetProfileDataAsync</c> 打一次 Admin 的 profile RPC，且该调用无异常保护；心跳类读操作的依赖链
    /// 应最短（SSO + Redis，不牵业务服务）。判定与 userinfo / introspection / actor_token 校验同源（见 §9.2）。
    ///
    /// 局限：**未接入闸门 1 的资源服务**只验 JWT 签名、不经 IS4，仍是"≤ AT 寿命"——Admin API 已在
    /// MixedBearerAuthentication 里接入同一判据（Contracts 的 KickWatermark）实现"下一次调用即 401"。
    ///
    /// Redis 异常时 fail-open 并记 Warning：踢人本就是"尽快下线"的尽力语义，不能因为水位线读取失败让
    /// userinfo / 模拟登录整体不可用（Cookie 侧 Redis 同样是硬依赖，真宕机时 SSO 本身已不可用）。
    /// </summary>
    public async Task IsActiveAsync(IsActiveContext context)
    {
        context.IsActive = true;

        if (context.Caller != IdentityServerConstants.ProfileIsActiveCallers.AccessTokenValidation)
        {
            return;
        }

        var subject = context.Subject;
        var sub = subject?.FindFirst(JwtClaimTypes.Subject)?.Value;
        if (string.IsNullOrEmpty(sub))
        {
            return;
        }

        // 缺 auth_time 无法判定，按未被踢（fail-open；判定公式见 KickWatermark）。
        // IS4 签发的带 sub 的令牌正常都有 auth_time：GrantValidationResult(subject, amr, ...) 写入当前时刻，
        // DefaultClaimsService.GetStandardSubjectClaims 再把它写进访问令牌（反编译 IS4 4.1.2 确认）；
        // token-exchange 签出的模拟令牌也不例外，其 auth_time 是兑换时刻——所以被模拟用户被踢（水位线晚于兑换时刻）后，
        // 经 IS4 校验的路径上该模拟会话同样会被切断。缺失只会来自非常规令牌。
        // 与 Cookie 的 fail-closed 相反：误拒 Cookie 的代价是重登一次，令牌侧无法判定时宁可放行，
        // 已被 Admin 删除的 refresh 行与被拒的门户 Cookie 仍是兜底。

        // sid 可无：refresh 回填之前签发的令牌没有 sid，此时只有 sub 级水位线（踢全部）能命中
        var sid = subject!.FindFirst(JwtClaimTypes.SessionId)?.Value;

        try
        {
            var clientId = context.Client?.ClientId ?? subject.FindFirst("client_id")?.Value;
            if (await _kickWatermarkReader.IsRevokedAsync(subject, sid, clientId))
            {
                context.IsActive = false;
                _logger.LogInformation(
                    "Access token of subject {SubjectId} (sid {SessionId}) revoked", sub, sid ?? "<none>");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read kick watermark for subject {SubjectId}; treating the token as active", sub);
        }
    }

    private async Task AddThirdPartyClaimsAsync(ProfileDataRequestContext context, Guid userId)
    {
        var request = _httpContextAccessor.HttpContext?.Request;
        if (request != null)
        {
            if (request.HasFormContentType && request.Form.TryGetValue("scheme", out var scheme))
            {
                if (string.IsNullOrEmpty(scheme))
                {
                    return;
                }

                var authUser = await _authClient.UserService.GetThirdPartyUserByUserIdAsync(new GetThirdPartyUserByUserIdModel
                {
                    Scheme = scheme!,
                    UserId = userId
                });

                if (authUser != null)
                {
                    foreach (var item in authUser.ClaimData)
                    {
                        if (item.Key == KickWatermark.GenerationClaim) continue;
                        AddOrUpdateClaims(context.IssuedClaims, new Claim(item.Key, item.Value), x => x.Type == item.Key);
                    }
                }
            }
        }
    }

    private void AddOrUpdateClaims(List<Claim> list, Claim item, Predicate<Claim> match)
    {
        int index = list.FindIndex(match);
        if (index != -1)
        {
            list[index] = item;
        }
        else
        {
            list.Add(item);
        }
    }
}
