// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Events;
using IdentityServer4.Models;
using IdentityServer4.Services;
using IdentityServer4.Stores;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.Events;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Xunit;
using IsGrant = IdentityServer4.Models.PersistedGrant;

namespace Masa.Auth.Web.Sso.Tests;

/// <summary>
/// 门户会话行的落库（<see cref="IdentityServerEventSink"/>）。
/// 门户行不对应任何真实客户端，但 PersistedGrant.ClientId 列非空：这里填的是行类型本身（sso_session），
/// 不是另造的客户端名；识别门户行靠 Type，没有任何逻辑读 ClientId 这一列。
/// </summary>
public class PortalSessionSinkTests
{
    [Fact]
    public async Task Login_success_stores_a_portal_row_keyed_by_subject_and_session()
    {
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        var row = Assert.Single(store.Stored);
        Assert.Equal(OnlineUserConsts.PortalSessionType, row.Type);
        Assert.Equal($"{OnlineUserConsts.PortalSessionKeyPrefix}sub-1:sid-1", row.Key);
        Assert.Equal("sub-1", row.SubjectId);
        Assert.Equal("sid-1", row.SessionId);
    }

    [Fact]
    public async Task Portal_row_client_id_is_the_row_type_not_an_invented_client_name()
    {
        var store = new RecordingGrantStore();
        var sink = NewSink(store, "sid-1");

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        var row = Assert.Single(store.Stored);
        Assert.False(string.IsNullOrEmpty(row.ClientId)); // 列非空
        Assert.Equal(OnlineUserConsts.PortalSessionType, row.ClientId);
    }

    [Fact]
    public async Task Login_without_a_browser_session_stores_no_portal_row()
    {
        // ROPC 等 token-only 登录没有 sid：它们的会话由 refresh_token 行承载
        var store = new RecordingGrantStore();
        var sink = NewSink(store, sessionId: null);

        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));

        Assert.Empty(store.Stored);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36 Edg/131.0", "masa-device:Edge · Windows")]
    [InlineData("unrecognized client", null)]
    [InlineData("okhttp/4.12", "masa-device:OkHttp")]
    [InlineData("Mobile/1 (Linux; Android 14; Pixel 8 Build/AP2A)", "masa-device:Pixel 8 · Android")]
    [InlineData("", null)]
    public async Task Login_records_only_recognized_device_information(string agent, string? expected)
    {
        var store = new RecordingGrantStore();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.UserAgent = agent;
        var sink = NewSink(store, "sid", new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http });
        await sink.PersistAsync(new UserLoginSuccessEvent("alice", "sub-1", "Alice"));
        Assert.Equal(expected, Assert.Single(store.Stored).Description);
    }

    static IdentityServerEventSink NewSink(IPersistedGrantStore store, string? sessionId, Microsoft.AspNetCore.Http.IHttpContextAccessor? http = null)
    {
        var session = DispatchProxy.Create<IUserSession, SessionProxy>();
        ((SessionProxy)(object)session).SessionId = sessionId;
        return new IdentityServerEventSink(NullLogger<IdentityServerEventSink>.Instance, session, store, http);
    }

    /// <summary>只实现事件接收器会用到的 <c>GetSessionIdAsync</c>，其余成员一调用就失败。</summary>
    class SessionProxy : DispatchProxy
    {
        public string? SessionId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IUserSession.GetSessionIdAsync)
                ? Task.FromResult(SessionId)
                : throw new InvalidOperationException($"unexpected call on the user session: {targetMethod?.Name}");
    }

    sealed class RecordingGrantStore : IPersistedGrantStore
    {
        public List<IsGrant> Stored { get; } = new();

        public Task StoreAsync(IsGrant grant)
        {
            Stored.Add(grant);
            return Task.CompletedTask;
        }

        public Task<IsGrant> GetAsync(string key) => throw new NotSupportedException();

        public Task<IEnumerable<IsGrant>> GetAllAsync(PersistedGrantFilter filter) => throw new NotSupportedException();

        public Task RemoveAsync(string key) => throw new NotSupportedException();

        public Task RemoveAllAsync(PersistedGrantFilter filter) => throw new NotSupportedException();
    }
}
