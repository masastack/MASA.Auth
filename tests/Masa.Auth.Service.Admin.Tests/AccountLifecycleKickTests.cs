// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Infrastructure.Dtos;
using Masa.Auth.Contracts.Admin.Infrastructure.Enums;
using Masa.Auth.Contracts.Admin.Subjects;
using Masa.Auth.Domain.Subjects.Aggregates;
using Masa.Auth.Domain.Subjects.Repositories;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.EntityFrameworkCore.Repositories;
using Masa.Auth.Service.Admin.Application.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects.Commands;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Masa.Auth.Service.Admin.Domain.Permissions.Services;
using Masa.Auth.Service.Admin.Domain.Subjects.Services;
using Masa.BuildingBlocks.Authentication.Identity;
using Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities;
using Masa.BuildingBlocks.Caching;
using Masa.BuildingBlocks.Data.UoW;
using Masa.BuildingBlocks.Ddd.Domain.Events;
using Masa.BuildingBlocks.Dispatcher.Events;
using Masa.BuildingBlocks.SearchEngine.AutoComplete;
using Masa.BuildingBlocks.SearchEngine.AutoComplete.Response;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum;
using Masa.BuildingBlocks.StackSdks.Auth.Contracts.Model;
using Masa.Utils.Ldap.Novell;
using Masa.Utils.Ldap.Novell.Entries;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 账号生命周期触发点（停用、删除、管理员重置密码、找回密码、LDAP 同步停用）之后踢掉该用户的全部会话；
/// 本人改密（已登录并验证了旧密码）有意不动会话，由反例用例固定下来（取舍见 docs/sso-online-user-kick.md）。
/// 用真实的命令处理器 / <see cref="LdapDomainService"/> + 真实的踢人服务 + SQLite（PersistedGrant 与生产同表），
/// Redis 用桩；落库收尾要走 BackgroundJob（静态）与 Webhook，用只落库的 <see cref="PersistingUserDomainService"/> 顶替。
/// 每个触发点一条用例，断言：sub 水位线写入、该用户的 grant 行被删（user_consent 保留，别人的行不受影响），
/// 并且踢人发生在主操作落库之后；另有反例（资料编辑、已停用账号、验证失败、本人改密）与“踢人失败不影响主操作”。
/// 这些触发点不写踢人审计（主操作有自己的审计），审计只在管理员手动强制下线的端点，见 <see cref="OnlineUserKickFlowTests"/>。
/// </summary>
public class AccountLifecycleKickTests : IDisposable
{
    static readonly Guid AdminId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    const string LdapObjectGuid = "ldap-object-guid-1";

    readonly SqliteAuthDb _db = new();
    readonly Dictionary<string, object?> _cacheStore = new();
    readonly long _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    readonly User _target;
    readonly User _bystander;
    readonly RedisRecorder _redis;

    //踢人发生的那一刻（第一次 Redis 写入）从数据库里读到的用户：用来验证主操作已经落库
    bool _userAtKickCaptured;
    User? _userAtKick;

    AuthDbContext Context => _db.Context;

    public AccountLifecycleKickTests()
    {
        _target = NewUser("target", "13800000001", "target@x.com", "old-secret");
        _bystander = NewUser("bystander", "13800000002", "bystander@x.com");
        Context.Set<User>().AddRange(_target, _bystander);
        Context.SaveChanges();

        Context.Set<PersistedGrant>().AddRange(
            Grant(_target, "rt-web", "refresh_token", "webapp", "sid-1"),
            Grant(_target, "sso-session:1", OnlineUserConsts.PortalSessionType, OnlineUserConsts.PortalSessionType, "sid-1"),
            Grant(_target, "rt-app", "refresh_token", "app1", null),
            Grant(_target, "consent", OnlineUserConsts.UserConsentType, "webapp", null),
            Grant(_bystander, "rt-bystander", "refresh_token", "webapp", "sid-b"));
        Context.SaveChanges();

        _redis = new RedisRecorder(_db, Subject(_target));
    }

    public void Dispose() => _db.Dispose();

    // ---------------------------------------------------------------- 账号停用

    [Fact]
    public async Task DisableUser_KicksAllSessions_AfterTheAccountIsDisabled()
    {
        WatchUserAtKick(_redis, _target.Id);

        await NewHandler().DisableUserAsync(new DisableUserCommand(new DisableUserModel("target")));

        Assert.False(_userAtKick!.Enabled);
        AssertTargetKicked();
    }

    [Fact]
    public async Task DisableUser_OnAnAlreadyDisabledAccount_DoesNotKickAgain()
    {
        _target.Disable();
        Context.SaveChanges();

        await NewHandler().DisableUserAsync(new DisableUserCommand(new DisableUserModel("target")));

        AssertNothingKicked();
    }

    //同一个接口既改资料也启停：只有 Enabled 由 true 变 false 才踢，资料编辑不能误踢
    [Theory]
    [InlineData(true, false, true)]   //停用
    [InlineData(true, true, false)]   //只改资料，保持启用
    [InlineData(false, false, false)] //对已停用的账号再次保存
    [InlineData(false, true, false)]  //重新启用：不再踢（旧会话早已被水位线作废，不会恢复）
    public async Task UpdateUser_KicksOnlyWhenEnabledFlipsFromTrueToFalse(bool wasEnabled, bool nowEnabled, bool expectKick)
    {
        if (!wasEnabled)
        {
            _target.Disable();
            Context.SaveChanges();
        }
        WatchUserAtKick(_redis, _target.Id);

        await NewHandler().UpdateUserAsync(new UpdateUserCommand(new UpdateUserDto(
            _target.Id, "target", "target", "新的显示名", "avatar.png", null, null, nowEnabled, "13800000001", null, "target@x.com",
            new AddressValueDto(), null, null, GenderTypes.Male)));

        //无论踢不踢，主操作都已落库
        var saved = ReadUser(_target.Id)!;
        Assert.Equal(nowEnabled, saved.Enabled);
        Assert.Equal("新的显示名", saved.DisplayName);

        if (expectKick)
        {
            Assert.False(_userAtKick!.Enabled);
            AssertTargetKicked();
        }
        else
        {
            AssertNothingKicked();
        }
    }

    // ---------------------------------------------------------------- 账号删除

    [Fact]
    public async Task RemoveUser_KicksAllSessions_AfterTheUserIsRemoved()
    {
        WatchUserAtKick(_redis, _target.Id);

        await NewHandler().RemoveUserAsync(new RemoveUserCommand(new RemoveUserDto(_target.Id)));

        Assert.Null(_userAtKick);
        AssertTargetKicked();
    }

    [Fact]
    public async Task DeleteAccount_KicksAllSessions_AfterTheAccountIsRemoved()
    {
        _cacheStore[CacheKey.MsgCodeDeleteAccountKey("13800000001")] = "888888";
        WatchUserAtKick(_redis, _target.Id);

        await NewHandler(currentUserId: _target.Id).DeleteAccountAsync(new DeleteAccountCommand("888888", null));

        Assert.Null(_userAtKick);
        AssertTargetKicked();
    }

    // ---------------------------------------------------------------- 密码

    [Fact]
    public async Task ResetUserPassword_KicksAllSessions_AfterTheNewPasswordIsSaved()
    {
        WatchUserAtKick(_redis, _target.Id);

        await NewHandler().ResetUserPasswordAsync(
            new ResetUserPasswordCommand(new ResetUserPasswordDto(_target.Id, "new-secret")));

        Assert.Equal(HashOf("new-secret"), _userAtKick!.Password);
        AssertTargetKicked();
    }

    //本人改密（已登录、需要旧密码）有意不处理会话：它是例行维护而不是失陷信号，要保留当前会话就写不了 sub 水位线、
    //覆盖也不完整，成本高于收益；需要时用找回密码（全部下线）或管理员“全部下线”，取舍见 docs/sso-online-user-kick.md
    [Fact]
    public async Task UpdateUserPassword_ByTheOwner_ChangesThePasswordAndLeavesEverySessionAlone()
    {
        await NewHandler(currentUserId: _target.Id).UpdateUserPasswordAsync(ChangePassword());
        await Context.SaveChangesAsync(); //落库由命令管道的工作单元完成，这里模拟它

        Assert.Equal(HashOf("new-secret"), ReadUser(_target.Id)!.Password);
        AssertNothingKicked();
    }

    [Fact]
    public async Task UpdateUserPassword_WithAWrongOldPassword_ChangesNothingAndKicksNobody()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => NewHandler(currentUserId: _target.Id).UpdateUserPasswordAsync(
            new UpdateUserPasswordCommand(new UpdateUserPasswordModel { Id = _target.Id, OldPassword = "wrong", NewPassword = "new-secret" })));

        AssertNothingKicked();
        Assert.Equal(HashOf("old-secret"), ReadUser(_target.Id)!.Password);
    }

    [Fact]
    public async Task ResetPassword_ByForgottenPasswordFlow_KicksAllSessions_AfterTheNewPasswordIsSaved()
    {
        _cacheStore[CacheKey.MsgCodeForgotPasswordKey("13800000001")] = "123456";
        WatchUserAtKick(_redis, _target.Id);

        //匿名流程：没有登录的操作人
        await NewHandler(currentUserId: Guid.Empty).ResetPasswordAsync(
            new ResetPasswordCommand(ResetPasswordTypes.PhoneNumber, "13800000001", "123456")
            {
                Password = "new-secret",
                ConfirmPassword = "new-secret"
            });

        Assert.Equal(HashOf("new-secret"), _userAtKick!.Password);
        AssertTargetKicked();
    }

    [Fact]
    public async Task ResetPassword_WithAWrongCaptcha_ChangesNothingAndKicksNobody()
    {
        _cacheStore[CacheKey.MsgCodeForgotPasswordKey("13800000001")] = "123456";

        await Assert.ThrowsAnyAsync<Exception>(() => NewHandler(currentUserId: Guid.Empty).ResetPasswordAsync(
            new ResetPasswordCommand(ResetPasswordTypes.PhoneNumber, "13800000001", "000000")
            {
                Password = "new-secret",
                ConfirmPassword = "new-secret"
            }));

        AssertNothingKicked();
        Assert.Equal(HashOf("old-secret"), ReadUser(_target.Id)!.Password);
    }

    // ---------------------------------------------------------------- 踢人失败不影响主操作

    [Fact]
    public async Task KickFailure_DoesNotFailThePrimaryOperation_AndIsLoggedAsAWarning()
    {
        var redis = new RedisRecorder(_db, Subject(_target)) { FailOn = "StringSetAsync" };
        var logger = new CapturingLogger<UserKickDomainService>();

        await NewHandler(redis: redis, kickLogger: logger)
            .DisableUserAsync(new DisableUserCommand(new DisableUserModel("target")));

        //主操作照常生效
        Assert.False(ReadUser(_target.Id)!.Enabled);
        //Redis 在删行之前失败：行原样保留，管理员可在在线用户页手动重踢（编排幂等）
        Assert.Equal(new[] { "consent", "rt-app", "rt-web", "sso-session:1" }, GrantKeys(_target));

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(Subject(_target), warning.Message);
    }

    // ---------------------------------------------------------------- LDAP 同步停用

    //AD 是账号状态的权威来源：已启用的账号在 AD 里被停用才踢；其余组合都不踢
    [Theory]
    [InlineData(true, true, true)]    //停用
    [InlineData(true, false, false)]  //无变化
    [InlineData(false, true, false)]  //本来就停用
    [InlineData(false, false, false)] //AD 重新启用：恢复账号，不踢
    public async Task LdapBatchSync_KicksOnlyAnEnabledUserDisabledInAd(bool enabledInAuth, bool disabledInAd, bool expectKick)
    {
        var (idp, user, redis) = await SeedLdapUserAsync(enabledInAuth);
        WatchUserAtKick(redis, user.Id);

        await NewLdapService(redis, idp).SyncLdapUserAsync(new List<LdapUser> { LdapAccount(disabledInAd) });

        Assert.Equal(!disabledInAd, ReadUser(user.Id)!.Enabled);
        if (expectKick)
        {
            Assert.False(_userAtKick!.Enabled);
            AssertKicked(redis, user, new[] { "consent-ldap" });
        }
        else
        {
            Assert.Empty(redis.Calls);
            Assert.Equal(new[] { "consent-ldap", "rt-ldap" }, GrantKeys(user));
        }
    }

    //员工同步（SyncFromLdapCommand）是另一条会停用账号的路径
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task LdapStaffSync_KicksOnlyAnEnabledUserDisabledInAd(bool enabledInAuth, bool disabledInAd, bool expectKick)
    {
        var (idp, user, redis) = await SeedLdapUserAsync(enabledInAuth);
        WatchUserAtKick(redis, user.Id);

        await NewStaffHandler(redis, idp, LdapAccount(disabledInAd)).SyncStaffAsync(new SyncFromLdapCommand());

        Assert.Equal(!disabledInAd, ReadUser(user.Id)!.Enabled);
        if (expectKick)
        {
            Assert.False(_userAtKick!.Enabled);
            AssertKicked(redis, user, new[] { "consent-ldap" });
        }
        else
        {
            Assert.Empty(redis.Calls);
            Assert.Equal(new[] { "consent-ldap", "rt-ldap" }, GrantKeys(user));
        }
    }

    // ---------------------------------------------------------------- 断言

    void AssertTargetKicked()
    {
        AssertKicked(_redis, _target, new[] { "consent" });
        //别人的会话不受影响
        Assert.Equal(new[] { "rt-bystander" }, GrantKeys(_bystander));
    }

    void AssertKicked(RedisRecorder redis, User subject, string[] remainingKeys)
    {
        Assert.True(_userAtKickCaptured, "没有发生任何 Redis 写入，说明没有踢人");

        //sub 水位线：键、值（踢人时刻的 unix 毫秒）、TTL（库里没有客户端，就是 Cookie 最长寿命）
        var watermark = Assert.Single(redis.StringSetWrites);
        Assert.Equal(OnlineUserConsts.KickedAtSubjectKey(Subject(subject)), watermark.Key);
        Assert.InRange(long.Parse(watermark.Value), _startedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.Equal(OnlineUserConsts.SsoCookieMaxLifetime, watermark.Expiry);

        //通知 SSO 发 backchannel logout
        Assert.Single(redis.StreamPayloads);

        //grant 行：只剩 user_consent
        Assert.Equal(remainingKeys, GrantKeys(subject));
    }

    void AssertNothingKicked()
    {
        Assert.Empty(_redis.Calls);
        Assert.Equal(new[] { "consent", "rt-app", "rt-web", "sso-session:1" }, GrantKeys(_target));
        Assert.Equal(new[] { "rt-bystander" }, GrantKeys(_bystander));
    }

    // ---------------------------------------------------------------- 装置

    void WatchUserAtKick(RedisRecorder redis, Guid userId)
    {
        redis.OnCall = () =>
        {
            if (_userAtKickCaptured) return;
            _userAtKickCaptured = true;
            _userAtKick = ReadUser(userId);
        };
    }

    //AsNoTracking：绕过身份映射，读到的是数据库里的真实值；已删除的用户（软删除过滤）读不到 -> null
    User? ReadUser(Guid id) => Context.Set<User>().AsNoTracking().FirstOrDefault(user => user.Id == id);

    List<string> GrantKeys(User subject)
    {
        var subjectId = Subject(subject);
        return Context.Set<PersistedGrant>().AsNoTracking()
            .Where(grant => grant.SubjectId == subjectId)
            .Select(grant => grant.Key)
            .OrderBy(key => key)
            .ToList();
    }

    static string Subject(User user) => user.Id.ToString();

    //本人（目标用户）用正确的旧密码改密
    UpdateUserPasswordCommand ChangePassword() => new(
        new UpdateUserPasswordModel { Id = _target.Id, OldPassword = "old-secret", NewPassword = "new-secret" });

    static PersistedGrant Grant(User user, string key, string type, string client, string? sid)
        => KickTestKit.Grant(Subject(user), key, type, client, sid);

    static User NewUser(string account, string phone, string email, string password = "")
        => new(account, account, null, account, password, "", email, phone);

    //密码按用户的密码类型（默认 MD5，确定性）加密后存储，比较用同一算法的结果
    static string HashOf(string password) => NewUser("hash", "13900000000", "hash@x.com", password).Password;

    IUnitOfWork NewUnitOfWork() => StubProxy.Create<IUnitOfWork>((method, _) =>
        method.Name == nameof(IUnitOfWork.SaveChangesAsync) ? (true, Context.SaveChangesAsync()) : (false, null));

    IDistributedCacheClient NewCache() => StubProxy.Create<IDistributedCacheClient>((method, args) =>
    {
        if (method.Name != "GetAsync" || !method.IsGenericMethod)
        {
            return (false, null);
        }

        _cacheStore.TryGetValue((string)args![0]!, out var stored);
        var valueType = method.ReturnType.GetGenericArguments()[0];
        return (true, typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(valueType).Invoke(null, new[] { stored }));
    });

    UserKickDomainService NewKickService(RedisRecorder redis, ILogger<UserKickDomainService>? logger = null)
        => redis.NewKickService(logger);

    CommandHandler NewHandler(Guid? currentUserId = null, RedisRecorder? redis = null, ILogger<UserKickDomainService>? kickLogger = null)
    {
        var unitOfWork = NewUnitOfWork();
        var userRepository = new UserRepository(Context, unitOfWork);
        var userContext = StubProxy.Create<IUserContext>((method, _) =>
            method.Name == nameof(IUserContext.GetUserId) ? (true, (object)(currentUserId ?? AdminId)) : (false, null));

        //这些触发点只用到用户仓储、落库、缓存（验证码）、用户上下文与踢人服务，其余依赖传 null
        return new CommandHandler(
            userRepository,
            StubProxy.Create<IAutoCompleteClient>(),
            Context,
            new PersistingUserDomainService(userRepository, unitOfWork),
            null!,
            NewCache(),
            null!,
            NullLogger<CommandHandler>.Instance,
            StubProxy.Create<IEventBus>(),
            null!,
            unitOfWork,
            null!,
            userContext,
            null!,
            NewKickService(redis ?? _redis, kickLogger));
    }

    //-------- LDAP

    async Task<(LdapIdp Idp, User User, RedisRecorder Redis)> SeedLdapUserAsync(bool enabledInAuth)
    {
        var idp = new LdapIdp("ldap.local", 389, false, "dc=local", "cn=root", "secret");
        Context.Set<LdapIdp>().Add(idp);
        await Context.SaveChangesAsync();

        var staff = new Staff("ldap", "ldap", "", "", "", GenderTypes.Male, "13800000009", "ldap@x.com", "", null, StaffTypes.Internal, true);
        var user = new User("ldap", "ldap", null, "ldap", "", "", "ldap@x.com", "13800000009",
            new ThirdPartyUser(idp.Id, LdapObjectGuid, "{}"), staff);
        if (!enabledInAuth)
        {
            user.Disable();
        }
        Context.Set<User>().Add(user);
        await Context.SaveChangesAsync();

        Context.Set<PersistedGrant>().AddRange(
            Grant(user, "rt-ldap", "refresh_token", "webapp", "sid-ldap"),
            Grant(user, "consent-ldap", OnlineUserConsts.UserConsentType, "webapp", null));
        await Context.SaveChangesAsync();

        return (idp, user, new RedisRecorder(_db, Subject(user)));
    }

    static LdapUser LdapAccount(bool disabledInAd) => new()
    {
        ObjectGuid = LdapObjectGuid,
        SamAccountName = "ldap",
        Name = "ldap",
        DisplayName = "ldap",
        EmailAddress = "ldap@x.com",
        Phone = "13800000009",
        UserAccountControl = UserAccountControl.NormalAccount | (disabledInAd ? UserAccountControl.AccountDisabled : 0)
    };

    LdapDomainService NewLdapService(RedisRecorder redis, LdapIdp idp)
    {
        var unitOfWork = NewUnitOfWork();
        var service = new LdapDomainService(
            Context,
            NewRealUserDomainService(unitOfWork),
            StubProxy.Create<IThirdPartyUserRepository>(),
            NullLogger<LdapDomainService>.Instance,
            NewKickService(redis),
            StubProxy.Create<IEventBus>());
        //GetIdentityProviderAsync 通过领域事件总线查询 LDAP 身份提供者
        service.SetDomainEventBus(StubProxy.Create<IDomainEventBus>((method, args) =>
        {
            if (method.Name == "PublishAsync" && args![0] is IdentityProviderByTypeQuery query)
            {
                query.Result = idp;
                return (true, Task.CompletedTask);
            }

            return (false, null);
        }));
        return service;
    }

    //批量同步走真实的 UserDomainService.UpdateRangeAsync（它不碰 BackgroundJob / Webhook），与 UserDomainServiceUpdateRangeTests 同样的装配
    UserDomainService NewRealUserDomainService(IUnitOfWork unitOfWork)
    {
        var autoComplete = StubProxy.Create<IAutoCompleteClient>((method, _) =>
            method.Name == nameof(IAutoCompleteClient.SetBySpecifyDocumentAsync) ? (true, Task.FromResult(new SetResponse(true, ""))) : (false, null));

        return new UserDomainService(
            new UserRepository(Context, unitOfWork),
            autoComplete,
            NullLogger<UserDomainService>.Instance,
            null!,
            StubProxy.Create<IDistributedCacheClient>(),
            new RoleDomainService(StubProxy.Create<IDomainEventBus>()),
            Context,
            unitOfWork,
            null!,
            null!);
    }

    StaffCommandHandler NewStaffHandler(RedisRecorder redis, LdapIdp idp, LdapUser ldapUser)
    {
        var unitOfWork = NewUnitOfWork();
        var provider = StubProxy.Create<ILdapProvider>((method, _) => method.Name switch
        {
            nameof(ILdapProvider.AuthenticateAsync) => (true, Task.FromResult(true)),
            nameof(ILdapProvider.GetAllUserAsync) => (true, YieldAsync(ldapUser)),
            _ => (false, null)
        });
        var factory = StubProxy.Create<ILdapFactory>((method, _) =>
            method.Name == nameof(ILdapFactory.CreateProvider) ? (true, provider) : (false, null));
        var ldapIdpRepository = StubProxy.Create<ILdapIdpRepository>((method, _) =>
            method.Name == "GetListAsync" && method.GetParameters() is [{ ParameterType: var parameterType }] && parameterType == typeof(CancellationToken)
                ? (true, Task.FromResult<IEnumerable<LdapIdp>>(new[] { idp }))
                : (false, null));

        return new StaffCommandHandler(
            null!,
            null!,
            NewCache(),
            NullLogger<CommandHandler>.Instance,
            StubProxy.Create<IEventBus>(),
            null!,
            factory,
            ldapIdpRepository,
            NewLdapService(redis, idp),
            new PersistingUserDomainService(new UserRepository(Context, unitOfWork), unitOfWork),
            Context,
            NewKickService(redis));
    }

    static async IAsyncEnumerable<LdapUser> YieldAsync(params LdapUser[] users)
    {
        await Task.CompletedTask;
        foreach (var user in users)
        {
            yield return user;
        }
    }

    /// <summary>
    /// 只做落库的 <see cref="UserDomainService"/>：与真实实现一样“仓储更新/移除 + 工作单元保存”，
    /// 但跳过要走 BackgroundJobManager（静态）与 Webhook 的收尾。
    /// </summary>
    sealed class PersistingUserDomainService : UserDomainService
    {
        readonly IUserRepository _userRepository;
        readonly IUnitOfWork _unitOfWork;

        public PersistingUserDomainService(IUserRepository userRepository, IUnitOfWork unitOfWork)
            : base(userRepository, null!, null!, null!, null!, null!, null!, unitOfWork, null!, null!)
        {
            _userRepository = userRepository;
            _unitOfWork = unitOfWork;
        }

        public override async Task UpdateAsync(User user)
        {
            await _userRepository.UpdateAsync(user);
            await _unitOfWork.SaveChangesAsync();
        }

        public override async Task RemoveAsync(Guid userId)
        {
            var user = await _userRepository.GetDetailAsync(userId);
            await _userRepository.RemoveAsync(user);
            await _unitOfWork.SaveChangesAsync();
        }
    }

    sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
