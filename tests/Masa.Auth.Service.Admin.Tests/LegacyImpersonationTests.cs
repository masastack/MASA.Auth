// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

// 旧版 impersonation 整体 [Obsolete]，测试直接引用它是有意的
#pragma warning disable CS0618

using System.Reflection;
using System.Text.Json;
using Masa.Auth.Contracts.Admin;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Service.Admin.Application.Subjects;
using Masa.Auth.Service.Admin.Application.Subjects.Commands;
using Masa.Auth.Service.Admin.Application.Subjects.Queries;
using Masa.Auth.Service.Admin.Infrastructure.CacheModels;
using Masa.BuildingBlocks.Authentication.Identity;
using Masa.BuildingBlocks.Caching;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// 旧版模拟登录的 Admin 一半（<c>POST/GET api/user/impersonate</c> 背后的 handler，已过时）；缓存用桩，不依赖 Redis/数据库。
/// 新流程见 <see cref="ImpersonateTokenCommandHandlerTests"/>。
/// </summary>
public class LegacyImpersonationTests
{
    static readonly Guid Actor = new(1, 0, 0, new byte[8]);
    static readonly Guid Target = new(2, 0, 0, new byte[8]);

    // ---------- POST：发票 ----------

    [Fact]
    public async Task Impersonate_stores_a_ticket_for_ten_minutes_under_the_legacy_key_and_returns_its_token()
    {
        var cache = new CacheHarness();
        var command = new ImpersonateUserCommand(Target, false);

        await NewCommandHandler(cache, Actor).ImpersonateAsync(command);

        var token = command.Result.ImpersonationToken;
        Assert.True(Guid.TryParse(token, out _), "票据应是随机 GUID 字符串");

        var write = Assert.Single(cache.Writes);
        // 键前缀不能变（新旧 Admin 共用 Redis）
        Assert.Equal($"impersonation_user:{token}", write.Key);
        Assert.Equal(TimeSpan.FromMinutes(10), write.Ttl);

        var ticket = Assert.IsType<ImpersonationCacheItem>(write.Value);
        Assert.Equal(Target, ticket.TargetUserId);
        Assert.Equal(Actor, ticket.ImpersonatorUserId);
        Assert.False(ticket.IsBackToImpersonator);
    }

    [Fact]
    public async Task Switching_back_to_the_impersonator_records_no_impersonator_on_the_ticket()
    {
        var cache = new CacheHarness();

        await NewCommandHandler(cache, Actor).ImpersonateAsync(new ImpersonateUserCommand(Target, true));

        var ticket = Assert.IsType<ImpersonationCacheItem>(Assert.Single(cache.Writes).Value);
        Assert.Equal(Target, ticket.TargetUserId);
        Assert.Equal(Guid.Empty, ticket.ImpersonatorUserId);
        Assert.True(ticket.IsBackToImpersonator);
    }

    [Fact]
    public async Task Each_call_issues_a_fresh_ticket()
    {
        var cache = new CacheHarness();
        var handler = NewCommandHandler(cache, Actor);
        var first = new ImpersonateUserCommand(Target, false);
        var second = new ImpersonateUserCommand(Target, false);

        await handler.ImpersonateAsync(first);
        await handler.ImpersonateAsync(second);

        Assert.NotEqual(first.Result.ImpersonationToken, second.Result.ImpersonationToken);
        Assert.Equal(2, cache.Writes.Count);
    }

    [Fact]
    public async Task Impersonate_without_a_login_user_is_rejected_and_stores_nothing()
    {
        var cache = new CacheHarness();

        var ex = await Assert.ThrowsAsync<UserFriendlyException>(
            () => NewCommandHandler(cache, Guid.Empty).ImpersonateAsync(new ImpersonateUserCommand(Target, false)));

        Assert.Equal(UserFriendlyExceptionCodes.USER_NOT_EXIST, ex.ErrorCode);
        Assert.Empty(cache.Writes);
    }

    // ---------- GET：读票 ----------

    [Fact]
    public async Task Reading_a_stored_ticket_returns_it()
    {
        var cache = new CacheHarness();
        var stored = new ImpersonationCacheItem(Target, false) { ImpersonatorUserId = Actor };
        cache.Store[CacheKey.ImpersonationUserKey("ticket-1")] = stored;

        var query = new ImpersonatedUserQuery("ticket-1");
        await NewQueryHandler(cache).GetImpersonatedUserAsync(query);

        Assert.Same(stored, query.Result);
    }

    [Fact]
    public async Task Reading_an_unknown_or_expired_ticket_is_rejected()
    {
        var query = new ImpersonatedUserQuery("expired-ticket");

        var ex = await Assert.ThrowsAsync<UserFriendlyException>(
            () => NewQueryHandler(new CacheHarness()).GetImpersonatedUserAsync(query));

        Assert.Equal(UserFriendlyExceptionCodes.IMPERSONATION_TOKEN_ERROR_MESSAGE, ex.ErrorCode);
    }

    [Fact]
    public async Task A_ticket_issued_by_Impersonate_can_be_read_back_by_the_query()
    {
        var cache = new CacheHarness();
        var command = new ImpersonateUserCommand(Target, false);
        await NewCommandHandler(cache, Actor).ImpersonateAsync(command);

        var query = new ImpersonatedUserQuery(command.Result.ImpersonationToken);
        await NewQueryHandler(cache).GetImpersonatedUserAsync(query);

        Assert.Equal(Target, query.Result.TargetUserId);
        Assert.Equal(Actor, query.Result.ImpersonatorUserId);
        Assert.False(query.Result.IsBackToImpersonator);
    }

    [Fact]
    public void Ticket_json_is_camelCase_with_the_three_properties_the_SSO_side_reads()
    {
        // SSO 的 LegacyImpersonationTicket 按这三个 camelCase 属性反序列化
        var ticket = new ImpersonationCacheItem(Target, true) { ImpersonatorUserId = Actor };

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ticket, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var names = json.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "impersonatorUserId", "isBackToImpersonator", "targetUserId" }, names);
        Assert.Equal(Target, json.RootElement.GetProperty("targetUserId").GetGuid());
        Assert.Equal(Actor, json.RootElement.GetProperty("impersonatorUserId").GetGuid());
        Assert.True(json.RootElement.GetProperty("isBackToImpersonator").GetBoolean());
    }

    // ---------- 对外契约与过时标记 ----------

    [Fact]
    public void Legacy_endpoints_keep_their_wire_contract()
    {
        var service = typeof(Masa.Auth.Service.Admin.Services.UserService);
        var post = service.GetMethod("ImpersonateAsync")!;
        var get = service.GetMethod("GetImpersonatedAsync")!;

        var postRoute = post.GetCustomAttribute<RoutePatternAttribute>()!;
        Assert.Equal("impersonate", postRoute.Pattern);
        Assert.Equal("Post", postRoute.HttpMethod);
        Assert.True(postRoute.StartWithBaseUri);

        var getRoute = get.GetCustomAttribute<RoutePatternAttribute>()!;
        Assert.Equal("impersonate", getRoute.Pattern);
        Assert.Equal("Get", getRoute.HttpMethod);
        Assert.True(getRoute.StartWithBaseUri);

        // SSO 读票时没有用户登录态，GET 必须匿名
        Assert.NotNull(get.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Null(post.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public void Every_restored_legacy_type_and_handler_is_marked_obsolete()
    {
        var service = typeof(Masa.Auth.Service.Admin.Services.UserService);
        var legacyMembers = new (string Name, MemberInfo? Member)[]
        {
            ("ImpersonateUserCommand", typeof(ImpersonateUserCommand)),
            ("ImpersonatedUserQuery", typeof(ImpersonatedUserQuery)),
            ("ImpersonationCacheItem", typeof(ImpersonationCacheItem)),
            ("CommandHandler.ImpersonateAsync", typeof(CommandHandler).GetMethod("ImpersonateAsync")),
            ("UserQueryHandler.GetImpersonatedUserAsync", typeof(UserQueryHandler).GetMethod("GetImpersonatedUserAsync")),
            ("UserService.ImpersonateAsync (POST api/user/impersonate)", service.GetMethod("ImpersonateAsync")),
            ("UserService.GetImpersonatedAsync (GET api/user/impersonate)", service.GetMethod("GetImpersonatedAsync")),
        };

        var notFound = legacyMembers.Where(m => m.Member is null).Select(m => m.Name).ToList();
        Assert.True(notFound.Count == 0, $"Legacy members not found (renamed or removed?): {string.Join(", ", notFound)}");

        var notObsolete = legacyMembers
            .Where(m => m.Member!.GetCustomAttribute<ObsoleteAttribute>() is null)
            .Select(m => m.Name)
            .ToList();
        Assert.True(notObsolete.Count == 0, $"Legacy members missing [Obsolete]: {string.Join(", ", notObsolete)}");
    }

    [Fact]
    public void Current_impersonate_token_flow_is_not_marked_obsolete()
    {
        // 反向护栏：新流程不能被标过时
        var service = typeof(Masa.Auth.Service.Admin.Services.UserService);

        Assert.Null(service.GetMethod("PostImpersonateTokenAsync")!.GetCustomAttribute<ObsoleteAttribute>());
        Assert.Null(typeof(ImpersonateTokenCommand).GetCustomAttribute<ObsoleteAttribute>());
        Assert.Null(typeof(ImpersonateTokenCommandHandler).GetMethod("ImpersonateTokenAsync")!.GetCustomAttribute<ObsoleteAttribute>());
    }

    // ---------- 测试装置 ----------

    static CommandHandler NewCommandHandler(CacheHarness cache, Guid userId)
    {
        var userContext = StubProxy.Create<IUserContext>((method, _) =>
            method.Name == nameof(IUserContext.GetUserId) ? (true, (object)userId) : (false, null));

        // 只用到缓存客户端与用户上下文
        return new CommandHandler(
            null!, null!, null!, null!, null!,
            cache.Client,
            null!, null!, null!, null!, null!, null!, null!, null!, null!,
            userContext,
            null!);
    }

    // 只用到缓存客户端
    static UserQueryHandler NewQueryHandler(CacheHarness cache)
        => new(null!, null!, cache.Client, null!, null!, null!, null!, null!);

    /// <summary>内存缓存桩：记录 SetAsync 的键/值/TTL，GetAsync 从 <see cref="Store"/> 读取。</summary>
    sealed class CacheHarness
    {
        public Dictionary<string, object?> Store { get; } = new();

        public List<(string Key, object? Value, TimeSpan? Ttl)> Writes { get; } = new();

        public IDistributedCacheClient Client { get; }

        public CacheHarness()
        {
            Client = StubProxy.Create<IDistributedCacheClient>((method, args) =>
            {
                switch (method.Name)
                {
                    case "SetAsync" when method.IsGenericMethod:
                        var key = (string)args![0]!;
                        Writes.Add((key, args[1], args[2] as TimeSpan?));
                        Store[key] = args[1];
                        return (true, Task.CompletedTask);

                    case "GetAsync" when method.IsGenericMethod:
                        Store.TryGetValue((string)args![0]!, out var stored);
                        var valueType = method.ReturnType.GetGenericArguments()[0];
                        var result = typeof(Task).GetMethod(nameof(Task.FromResult))!
                            .MakeGenericMethod(valueType)
                            .Invoke(null, new[] { stored });
                        return (true, result);

                    default:
                        return (false, null);
                }
            });
        }
    }
}
