// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Text.Json;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using StackExchange.Redis;

namespace Masa.Auth.Web.Sso.Infrastructure.Services;

public class UserProfileService : IProfileService
{
    readonly IAuthClient _authClient;
    readonly IHttpContextAccessor _httpContextAccessor;
    readonly IKickWatermarkReader _kickWatermarkReader;
    readonly ILogger<UserProfileService> _logger;
    readonly IConnectionMultiplexer _mux;
    readonly IMcpResourceCatalog _mcpCatalog;

    public UserProfileService(
        IAuthClient authClient,
        IHttpContextAccessor httpContextAccessor,
        IKickWatermarkReader kickWatermarkReader,
        ILogger<UserProfileService> logger,
        IConnectionMultiplexer mux,
        IMcpResourceCatalog mcpCatalog)
    {
        _authClient = authClient;
        _httpContextAccessor = httpContextAccessor;
        _kickWatermarkReader = kickWatermarkReader;
        _logger = logger;
        _mux = mux;
        _mcpCatalog = mcpCatalog ?? throw new ArgumentNullException(nameof(mcpCatalog));
    }

    public async Task GetProfileDataAsync(ProfileDataRequestContext context)
    {
        // 面向 MCP 工具的 Access Token 按 OAuth scope 声明的 UserClaims 白名单发 claim（默认不外发手机号/员工 ID 等 PII）；
        // 非 MCP 的人类普通令牌保持原有全量 claim 行为不变。
        if (await IsMcpResourceTokenAsync(context))
        {
            var requestedTypes = new HashSet<string>(context.RequestedClaimTypes ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var allowedTypes = new HashSet<string>(requestedTypes, StringComparer.Ordinal)
            {
                // 委派归因 claim 属于安全核心语义必须放行；用户业务 PII claim 仍受 scope 白名单约束
                Mcp.McpTokenConstants.AgentIdClaim,
                Mcp.McpTokenConstants.PrincipalTypeClaim,
                "act"
            };

            foreach (var c in context.Subject.Claims)
            {
                if (allowedTypes.Contains(c.Type) || c.Type == "sub")
                    context.IssuedClaims.Add(new Claim(c.Type, c.Value, c.ValueType));
            }

            if (requestedTypes.Count > 0)
            {
                var subValue = context.Subject.Claims.FirstOrDefault(c => c.Type == IdentityClaimConsts.USER_ID)?.Value;
                if (Guid.TryParse(subValue, out var uid))
                {
                    var claimValues = await _authClient.UserService.GetClaimValuesAsync(uid);
                    foreach (var cv in claimValues)
                    {
                        if (requestedTypes.Contains(cv.Key))
                            AddOrUpdateClaims(context.IssuedClaims, new Claim(cv.Key, cv.Value), x => x.Type == cv.Key);
                    }
                }
            }
            return;
        }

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
                    AddOrUpdateClaims(context.IssuedClaims, new Claim(claimValue.Key, claimValue.Value), x => x.Type == claimValue.Key);
                }

                await AddThirdPartyClaimsAsync(context, userId);
            }
        }
    }

    async Task<bool> IsMcpResourceTokenAsync(ProfileDataRequestContext context)
    {
        // 同时覆盖 access_token 签发与 /connect/userinfo（不能只靠 token 请求表单带 resource 判断，避免省略 resource 绕过 PII 过滤）
        var caller = context.Caller;
        if (!caller.Equals(IdentityServerConstants.ProfileDataCallers.ClaimsProviderAccessToken, StringComparison.Ordinal)
            && !caller.Equals(IdentityServerConstants.ProfileDataCallers.UserInfoEndpoint, StringComparison.Ordinal))
            return false;

        var mcpScopes = await _mcpCatalog.GetScopeNamesAsync();
        var resources = context.RequestedResources ?? context.ValidatedRequest?.ValidatedResources;
        if (mcpScopes.Count > 0)
        {
            if (resources?.Resources?.ApiScopes?.Any(s => s.Name != null && mcpScopes.Contains(s.Name)) == true)
                return true;

            if (context.Subject?.FindAll("scope").SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Any(mcpScopes.Contains) == true)
                return true;
        }

        // 兜底：请求携带了 RFC 8707 resource 参数即按面向资源的 OAuth 2.1 令牌处理，目录快照暂不可用时也不外泄 PII
        return context.ValidatedRequest?.Raw?.GetValues("resource") is { Length: > 0 };
    }

    /// <summary>
    /// IS4 用它判断"该用户的这个令牌是否仍被允许使用"。这里只查两类撤销水位线：用户踢人水位线、Agent 撤销水位线
    /// （不实现 JWT 单 token 黑名单；IS4 原生 <c>/connect/revocation</c> 只撤 refresh / reference token）。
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
    /// 应最短（SSO + Redis，不牵业务服务）。判定与 userinfo / introspection / actor_token 校验同源（响应约定见 docs/sso-online-user-kick.md 第 3 节）。
    ///
    /// 局限：**未接入闸门 1 的资源服务**只验 JWT 签名、不经 IS4，仍是"≤ AT 寿命"——Admin API 已在
    /// MixedBearerAuthentication 里接入同一判据（Contracts 的 KickWatermark）实现"下一次调用即 401"。
    ///
    /// Redis 异常时 fail-open 并记 Warning：踢人本就是"尽快下线"的尽力语义，不能因为水位线读取失败让
    /// userinfo / 模拟登录整体不可用。SSO 的其它检查点（授权码 / refresh 兑换、authorize、门户 Cookie）同一口径，
    /// 读取都带 300 毫秒上限（SsoKickWatermark.ReadTimeout）；Cookie 侧的 fail-closed 只保留给"读得到水位线但票据缺 IssuedUtc"。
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

        // Agent 撤销水位线（手动吊销/停用/删除 Agent 时写入）：只对含 agent_id 的 Agent 令牌查一次 Redis；普通人类令牌零额外查询
        if (context.IsActive && ResolveAgentId(subject) is Guid agentId)
        {
            try
            {
                var value = await _mux.GetDatabase().StringGetAsync(AgentAuthRedisKeys.RevokedAtKey(agentId))
                    .WaitAsync(TimeSpan.FromMilliseconds(300));
                var iat = TryGetLongClaim(subject, "iat") ?? TryGetLongClaim(subject, "auth_time");
                if (value.HasValue && AgentAuthRedisKeys.IsRevokedByWatermark(value.ToString(), iat))
                {
                    context.IsActive = false;
                    _logger.LogInformation("Access token revoked by Agent revocation watermark for agent {AgentId}", agentId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed checking Agent revocation watermark in Redis for agent {AgentId}; failing closed for agent token", agentId);
                context.IsActive = false;
            }
        }
    }

    // 只认明确的 agent_id claim：管理员模拟 token 的 act.sub 是管理员用户 Id，不能误当 AgentId 去查水位线并在 Redis 故障时误拒
    static Guid? ResolveAgentId(ClaimsPrincipal subject) =>
        Guid.TryParse(subject.FindFirst(Mcp.McpTokenConstants.AgentIdClaim)?.Value, out var id) ? id : null;

    static long? TryGetLongClaim(ClaimsPrincipal subject, string type) =>
        long.TryParse(subject.FindFirst(type)?.Value, out var v) ? v : null;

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
