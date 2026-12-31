// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Reflection;
using System.Security.Claims;
using IdentityServer4;
using IdentityServer4.Models;
using IdentityServer4.Validation;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Masa.Auth.Web.Sso.Infrastructure.Services;
using Masa.BuildingBlocks.StackSdks.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 收敛后的撤销水位线行为测试（SSO <see cref="UserProfileService.IsActiveAsync"/>）：
/// 不再查任何 JWT 单 token 黑名单（不查 jti 键、不查哈希键）；人类踢人水位线 fail-open；Agent 撤销水位线 fail-closed。
/// </summary>
public class TokenRevocationTests
{
    sealed class RecordingRedis
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);
        public List<string> GetKeys { get; } = new();
        public bool ThrowOnRead { get; set; }

        public IConnectionMultiplexer CreateMux()
        {
            var db = DispatchProxy.Create<IDatabase, DbProxy>();
            ((DbProxy)(object)db).Owner = this;
            var mux = DispatchProxy.Create<IConnectionMultiplexer, MuxProxy>();
            ((MuxProxy)(object)mux).Db = db;
            return mux;
        }

        class MuxProxy : DispatchProxy
        {
            public IDatabase? Db;
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
                => targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase) ? Db : null;
        }

        class DbProxy : DispatchProxy
        {
            public RecordingRedis Owner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod?.Name == nameof(IDatabase.StringGetAsync))
                {
                    var key = args![0]!.ToString()!;
                    lock (Owner.GetKeys) Owner.GetKeys.Add(key);
                    if (Owner.ThrowOnRead) throw new InvalidOperationException("redis down");
                    return Task.FromResult(Owner.Store.TryGetValue(key, out var value) ? new RedisValue(value) : RedisValue.Null);
                }
                return null;
            }
        }
    }

    sealed class StubKickReader : IKickWatermarkReader
    {
        public long? SidKickedAtMs { get; set; }
        public long? SubKickedAtMs { get; set; }
        public bool ThrowOnRead { get; set; }

        public Task<long?> GetKickedAtMsAsync(string? sid, string? sub)
        {
            if (ThrowOnRead) throw new InvalidOperationException("kick reader down");
            return Task.FromResult(sid != null ? SidKickedAtMs : SubKickedAtMs);
        }

        public Task<bool> IsClientRevokedAsync(string sub, string sid, string clientId) => Task.FromResult(false);
    }

    static UserProfileService ProfileService(IConnectionMultiplexer mux, IKickWatermarkReader kickReader) =>
        new(null!, new HttpContextAccessor(), kickReader, NullLogger<UserProfileService>.Instance, mux, new StubMcpResourceCatalog());

    static ClaimsPrincipal TokenPrincipal(string sub, string? agentId = null, string? jti = "jti-1", long? authTime = 1000, long? iat = 1000)
    {
        var claims = new List<Claim>
        {
            new("sub", sub),
            new("auth_time", authTime.ToString() ?? ""),
            new("iat", iat.ToString() ?? "")
        }.Where(c => c.Value.Length > 0).ToList();
        if (jti != null) claims.Add(new Claim("jti", jti));
        if (agentId != null) claims.Add(new Claim("agent_id", agentId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    static async Task<bool> IsActiveAsync(UserProfileService service, ClaimsPrincipal principal, string caller = IdentityServerConstants.ProfileIsActiveCallers.AccessTokenValidation)
    {
        var context = new IsActiveContext(principal, new Client { ClientId = "client" }, caller);
        await service.IsActiveAsync(context);
        return context.IsActive;
    }

    [Fact]
    public async Task IsActive_non_access_token_caller_skips_watermarks()
    {
        var redis = new RecordingRedis();
        var agentId = Guid.NewGuid();
        redis.Store[AgentAuthRedisKeys.RevokedAtKey(agentId)] = "2000000";
        var service = ProfileService(redis.CreateMux(), new StubKickReader { SubKickedAtMs = 9_999_999 });

        Assert.True(await IsActiveAsync(service, TokenPrincipal(Guid.NewGuid().ToString(), agentId.ToString(), authTime: 1000, iat: 1000), "authorize"));
        Assert.Empty(redis.GetKeys);
    }

    [Fact]
    public async Task IsActive_jti_blacklist_key_is_no_longer_read_or_honored()
    {
        var redis = new RecordingRedis();
        // 即便 Redis 里残留旧版本写入的黑名单键，收敛后的服务也绝不读取、不据此拒绝
        redis.Store["agent:revoked:jti:jti-1"] = "1";
        var service = ProfileService(redis.CreateMux(), new StubKickReader());

        Assert.True(await IsActiveAsync(service, TokenPrincipal(Guid.NewGuid().ToString(), jti: "jti-1")));
        Assert.Empty(redis.GetKeys);
    }

    [Fact]
    public async Task IsActive_user_kick_watermark_revokes_and_reader_failure_fails_open()
    {
        var redis = new RecordingRedis();
        var userId = Guid.NewGuid().ToString();
        var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var kickedService = ProfileService(redis.CreateMux(), new StubKickReader { SubKickedAtMs = (nowSeconds + 3600) * 1000 });
        Assert.False(await IsActiveAsync(kickedService, TokenPrincipal(userId, authTime: nowSeconds)));

        var failOpenService = ProfileService(redis.CreateMux(), new StubKickReader { ThrowOnRead = true });
        Assert.True(await IsActiveAsync(failOpenService, TokenPrincipal(userId, authTime: nowSeconds)));
    }

    [Fact]
    public async Task IsActive_agent_watermark_revokes_by_watermark_time_and_fails_closed_on_redis_error()
    {
        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var principal = TokenPrincipal(userId.ToString(), agentId.ToString(), authTime: 1000, iat: 1000);
        var key = AgentAuthRedisKeys.RevokedAtKey(agentId);

        // 水位线 2000s > iat 1000s → 撤销
        var revokedRedis = new RecordingRedis();
        revokedRedis.Store[key] = "2000000";
        Assert.False(await IsActiveAsync(ProfileService(revokedRedis.CreateMux(), new StubKickReader()), principal));

        // 水位线 500s < iat 1000s → 不撤销
        var beforeRedis = new RecordingRedis();
        beforeRedis.Store[key] = "500000";
        Assert.True(await IsActiveAsync(ProfileService(beforeRedis.CreateMux(), new StubKickReader()), principal));

        // Redis 读异常 → fail-closed 拒绝（Agent 撤销线与普通人类踢人 fail-open 严格区分）
        var downRedis = new RecordingRedis { ThrowOnRead = true };
        Assert.False(await IsActiveAsync(ProfileService(downRedis.CreateMux(), new StubKickReader()), principal));
    }
}
