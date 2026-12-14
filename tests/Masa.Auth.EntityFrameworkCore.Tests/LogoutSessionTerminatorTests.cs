// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IdentityServer4.EntityFramework.DbContexts;
using IdentityServer4.EntityFramework.Options;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;
// 与 CustomTokenRequestValidatorGrantCleanupTests 相同的原因：固定为 IS4 EF 的实体，不要绑到 Masa 包里的同名实体
using GrantEntity = IdentityServer4.EntityFramework.Entities.PersistedGrant;

namespace Masa.Auth.EntityFrameworkCore.Tests;

/// <summary>
/// 用户主动登出时对浏览器会话的终止（<see cref="LogoutSessionTerminator"/>），直接对真实的
/// IS4 <see cref="PersistedGrantDbContext"/>（SQLite）执行：删行的谓词绑错实体类型时，编译能过、运行时才抛异常，
/// 又会被"失败只记日志"吞掉——只有执行并断言行真的没了才能发现。
/// </summary>
public class LogoutSessionTerminatorTests : IDisposable
{
    const string Sub = "sub-1";
    const string Sid = "sid-1";

    readonly SqliteConnection _connection;
    readonly PersistedGrantDbContext _context;
    readonly DateTime _now = DateTime.UtcNow;

    public LogoutSessionTerminatorTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = NewContext(_connection, createSchema: true);
    }

    #region 删行

    [Fact]
    public async Task Terminate_removes_every_grant_of_the_browser_session_and_nothing_else()
    {
        await SeedAsync(
            // 这个浏览器会话（sid-1）：两个客户端的 refresh_token（含已消费的轮换旧行）、授权码、门户会话行
            Row("rt-pm", "refresh_token", Sub, Sid, clientId: "pm-ui"),
            Row("rt-pm-old", "refresh_token", Sub, Sid, clientId: "pm-ui", consumed: true),
            Row("rt-dcc", "refresh_token", Sub, Sid, clientId: "dcc-ui"),
            Row("code", "authorization_code", Sub, Sid, clientId: "pm-ui"),
            Row($"{OnlineUserConsts.PortalSessionKeyPrefix}{Sub}:{Sid}", OnlineUserConsts.PortalSessionType, Sub, Sid,
                clientId: OnlineUserConsts.PortalSessionType),
            // 同一用户的其他浏览器会话 / App 登录：不受影响（登出只终止这一个浏览器会话）
            Row("rt-other-browser", "refresh_token", Sub, "sid-2", clientId: "pm-ui"),
            Row("rt-app", "refresh_token", Sub, OnlineUserConsts.AppSessionPrefix + "abc", clientId: "mobile"),
            Row("rt-legacy-app", "refresh_token", Sub, null, clientId: "mobile"),
            // 用户同意记录：登出不撤销"记住授权"（user_consent 本来没有 sid；这里另给一行带 sid 的，证明是显式排除而不是靠巧合）
            Row("consent", OnlineUserConsts.UserConsentType, Sub, null, clientId: "pm-ui"),
            Row("consent-with-sid", OnlineUserConsts.UserConsentType, Sub, Sid, clientId: "pm-ui"),
            // 别的用户
            Row("rt-other-user", "refresh_token", "sub-2", "sid-3", clientId: "pm-ui"));

        await NewTerminator().TerminateAsync(Sub, Sid);

        Assert.Equal(
            Keys("rt-other-browser", "rt-app", "rt-legacy-app", "consent", "consent-with-sid", "rt-other-user"),
            await RemainingKeysAsync());
    }

    [Fact]
    public async Task Terminate_only_matches_the_given_subject_even_if_the_session_id_collides()
    {
        // sid 是 IS4 生成的随机值，实际不会撞；谓词仍然要同时限定用户，避免一个参数写错就误删别人的会话
        await SeedAsync(
            Row("mine", "refresh_token", Sub, Sid, clientId: "pm-ui"),
            Row("theirs", "refresh_token", "sub-2", Sid, clientId: "pm-ui"));

        await NewTerminator().TerminateAsync(Sub, Sid);

        Assert.Equal(Keys("theirs"), await RemainingKeysAsync());
    }

    [Theory]
    [InlineData(null, Sid)]
    [InlineData("", Sid)]
    [InlineData(Sub, null)]
    [InlineData(Sub, "")]
    public async Task Terminate_with_a_missing_subject_or_session_does_nothing(string? sub, string? sid)
    {
        // 空 sid 绝不能退化成"只按用户删"：那会把用户所有设备的会话都登出
        await SeedAsync(
            Row("rt-1", "refresh_token", Sub, Sid, clientId: "pm-ui"),
            Row("rt-legacy-app", "refresh_token", Sub, null, clientId: "mobile"));
        var watermarks = new RecordingWriter(_context);

        await NewTerminator(watermarks).TerminateAsync(sub!, sid!);

        Assert.Empty(watermarks.Written);
        Assert.Equal(Keys("rt-1", "rt-legacy-app"), await RemainingKeysAsync());
    }

    #endregion

    #region 水位线与失败处理

    [Fact]
    public async Task Terminate_writes_the_watermark_before_it_removes_any_row()
    {
        // 水位线先于删行：之后即便删行失败，这个会话签发的凭证也已经不会再被接受
        await SeedAsync(
            Row("rt-1", "refresh_token", Sub, Sid, clientId: "pm-ui"),
            Row("rt-2", "refresh_token", Sub, Sid, clientId: "dcc-ui"));
        var watermarks = new RecordingWriter(_context);

        await NewTerminator(watermarks).TerminateAsync(Sub, Sid);

        Assert.Equal(new[] { Sid }, watermarks.Written);
        Assert.Equal(new[] { 2 }, watermarks.RowsAtWrite);
        Assert.Empty(await RemainingKeysAsync());
    }

    [Fact]
    public async Task A_failing_watermark_write_does_not_stop_the_rows_from_being_removed()
    {
        await SeedAsync(Row("rt-1", "refresh_token", Sub, Sid, clientId: "pm-ui"));
        var logger = new ListLogger<LogoutSessionTerminator>();
        var terminator = NewTerminator(new RecordingWriter(_context) { Failure = new InvalidOperationException("redis is down") }, logger);

        await terminator.TerminateAsync(Sub, Sid); // 不抛异常

        Assert.Empty(await RemainingKeysAsync());
        var error = Assert.Single(logger.Errors);
        Assert.Contains("watermark", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_failing_row_removal_does_not_stop_the_watermark_and_never_throws()
    {
        // 连接到一个没有建表的库：ExecuteDelete 一定失败
        using var brokenConnection = new SqliteConnection("DataSource=:memory:");
        brokenConnection.Open();
        var watermarks = new RecordingWriter(_context);
        var logger = new ListLogger<LogoutSessionTerminator>();
        var terminator = new LogoutSessionTerminator(
            watermarks, NewContext(brokenConnection, createSchema: false), logger);

        await terminator.TerminateAsync(Sub, Sid); // 不抛异常

        Assert.Equal(new[] { Sid }, watermarks.Written);
        var error = Assert.Single(logger.Errors);
        Assert.Contains("grants", error, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region 装置

    LogoutSessionTerminator NewTerminator(IKickWatermarkWriter? watermarks = null, ILogger<LogoutSessionTerminator>? logger = null)
        => new(watermarks ?? new RecordingWriter(_context), _context, logger ?? new ListLogger<LogoutSessionTerminator>());

    static PersistedGrantDbContext NewContext(SqliteConnection connection, bool createSchema)
    {
        var context = new PersistedGrantDbContext(
            new DbContextOptionsBuilder<PersistedGrantDbContext>().UseSqlite(connection).Options,
            new OperationalStoreOptions());
        if (createSchema)
        {
            context.Database.EnsureCreated();
        }
        return context;
    }

    GrantEntity Row(string key, string type, string subjectId, string? sessionId, string clientId, bool consumed = false) => new()
    {
        Key = key,
        Type = type,
        SubjectId = subjectId,
        ClientId = clientId,
        SessionId = sessionId,
        CreationTime = _now.AddHours(-3),
        Expiration = _now.AddDays(30),
        ConsumedTime = consumed ? _now.AddHours(-1) : null,
        Data = "{}"
    };

    async Task SeedAsync(params GrantEntity[] rows)
    {
        _context.PersistedGrants.AddRange(rows);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    async Task<List<string>> RemainingKeysAsync()
        => (await _context.PersistedGrants.AsNoTracking().Select(g => g.Key).ToListAsync())
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

    static List<string> Keys(params string[] keys) => keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>记录水位线写入，并抓取写入那一刻库里还剩多少行（验证"先写水位线、后删行"）。</summary>
    sealed class RecordingWriter : IKickWatermarkWriter
    {
        readonly PersistedGrantDbContext _context;

        public RecordingWriter(PersistedGrantDbContext context) => _context = context;

        public Exception? Failure { get; init; }
        public List<string> Written { get; } = new();
        public List<int> RowsAtWrite { get; } = new();

        public Task MarkSessionKickedAsync(string sessionId)
        {
            Written.Add(sessionId);
            RowsAtWrite.Add(_context.PersistedGrants.AsNoTracking().Count());
            return Failure == null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    #endregion
}
