// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Security.Claims;
using System.Text;
using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Contracts.Admin.Mcp;
using Masa.Auth.Domain.Permissions.Aggregates;
using Masa.Auth.EntityFrameworkCore;
using Masa.Auth.Mcp.AspNetCore;
using Masa.Auth.Service.Admin.Mcp;
using Masa.Auth.Service.Admin.Mcp.Registration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using StackExchange.Redis;
using Xunit;
using PermissionTypes = Masa.BuildingBlocks.StackSdks.Auth.Contracts.Enum.PermissionTypes;

namespace Masa.Auth.Service.Admin.Tests;

public class McpToolScopeCatalogTests
{
    [McpServerToolType]
    sealed class MissingScopeTools
    {
        [McpServerTool(Name = "tool_missing_scope")]
        public string Run() => "x";
    }

    [McpServerToolType]
    [McpToolScope("biz.tool.default")]
    public sealed class ClassLevelScopeTools
    {
        [McpServerTool(Name = "tool_default")]
        public string Run() => "x";

        [McpServerTool(Name = "tool_override")]
        [McpToolScope("biz.tool.other")]
        public string Run2() => "y";
    }

    [McpServerToolType]
    sealed class BadScopeTools
    {
        [McpServerTool(Name = "tool_bad")]
        [McpToolScope("   ")]
        public string Run() => "x";
    }

    [McpServerToolType]
    sealed class NonPublicMethodTools
    {
        [McpServerTool(Name = "private_tool")]
        [McpToolScope("biz.tool.private")]
        string Run() => "x";
    }

    [McpServerToolType]
    sealed class QuoteScopeTools
    {
        [McpServerTool(Name = "quote_scope")]
        [McpToolScope("bad\"scope")]
        public string Run() => "x";
    }

    [McpServerToolType]
    sealed class BackslashScopeTools
    {
        [McpServerTool(Name = "backslash_scope")]
        [McpToolScope("bad\\scope")]
        public string Run() => "x";
    }

    [McpServerToolType]
    sealed class NonAsciiScopeTools
    {
        [McpServerTool(Name = "non_ascii_scope")]
        [McpToolScope("权限.read")]
        public string Run() => "x";
    }

    [McpServerToolType]
    sealed class DupA
    {
        [McpServerTool(Name = "same_tool")]
        [McpToolScope("s.a")]
        public string Run() => "a";
    }

    [McpServerToolType]
    sealed class DupB
    {
        [McpServerTool(Name = "same_tool")]
        [McpToolScope("s.b")]
        public string Run() => "b";
    }

    [Fact]
    public void Tool_without_scope_attribute_fails_fast()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(MissingScopeTools) }));
        Assert.Contains("tool_missing_scope", ex.Message);
    }

    [Fact]
    public void Class_level_scope_applies_and_method_level_overrides()
    {
        var catalog = new McpToolScopeCatalog(new[] { typeof(ClassLevelScopeTools) });
        Assert.Equal("biz.tool.default", catalog.ScopeForTool("tool_default"));
        Assert.Equal("biz.tool.other", catalog.ScopeForTool("tool_override"));
        Assert.Equal(new[] { "biz.tool.default", "biz.tool.other" }, catalog.AllScopes);
    }

    [Fact]
    public void Blank_scope_or_duplicate_tool_name_fails_fast()
    {
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(BadScopeTools) }));
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(DupA), typeof(DupB) }));
    }

    [Fact]
    public void Non_public_tool_method_fails_fast_because_WithTools_would_register_it_unscanned()
    {
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(NonPublicMethodTools) }));
    }

    [Fact]
    public void Scope_with_quote_backslash_or_non_ascii_fails_rfc6749_token_validation()
    {
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(QuoteScopeTools) }));
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(BackslashScopeTools) }));
        Assert.Throws<InvalidOperationException>(() => new McpToolScopeCatalog(new[] { typeof(NonAsciiScopeTools) }));
    }
}

public class McpToolPipelineTests
{
    sealed class FakeChecker : IMcpToolPermissionChecker
    {
        public bool Allowed { get; set; } = true;
        public bool ThrowOnCheck { get; set; }
        public List<string> CheckedScopes { get; } = new();

        public Task<McpPermissionDecision> CheckAsync(ClaimsPrincipal user, string requiredScope, CancellationToken cancellationToken = default)
        {
            CheckedScopes.Add(requiredScope);
            if (ThrowOnCheck) throw new InvalidOperationException("simulated rbac backend outage");
            return Task.FromResult(Allowed ? McpPermissionDecision.Allow : McpPermissionDecision.Deny("无权限"));
        }
    }

    static McpToolScopeCatalog Catalog() => new(new[] { typeof(McpToolScopeCatalogTests.ClassLevelScopeTools) });

    static ClaimsPrincipal UserWithScopes(params string[] scopes)
    {
        var identity = new ClaimsIdentity("test");
        foreach (var s in scopes) identity.AddClaim(new Claim("scope", s));
        identity.AddClaim(new Claim("sub", "user-1"));
        return new ClaimsPrincipal(identity);
    }

    static void SetChecker(HttpContext ctx, IMcpToolPermissionChecker? checker)
    {
        var services = new ServiceCollection();
        if (checker != null) services.AddSingleton(checker);
        ctx.RequestServices = services.BuildServiceProvider();
    }

    static DefaultHttpContext PostContext(string body, string path = "/mcp")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("localhost", 18102);
        ctx.Request.Method = "POST";
        ctx.Request.Path = path;
        ctx.Request.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Request.ContentLength = bytes.Length;
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    [Fact]
    public async Task Missing_tool_scope_returns_403_insufficient_scope_and_never_calls_rbac()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var ctx = PostContext("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        ctx.User = UserWithScopes("some.other.scope");
        var checker = new FakeChecker();

        SetChecker(ctx, checker);
        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });

        Assert.False(nextCalled);
        Assert.Equal(403, ctx.Response.StatusCode);
        var header = ctx.Response.Headers["WWW-Authenticate"].ToString();
        Assert.Contains("insufficient_scope", header);
        Assert.Contains("scope=\"biz.tool.default\"", header);
        Assert.Contains("resource_metadata=\"https://localhost:18102/.well-known/oauth-protected-resource\"", header);
        Assert.Empty(checker.CheckedScopes);
    }

    [Fact]
    public async Task Scope_present_but_rbac_denied_returns_access_denied_without_insufficient_scope_challenge()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var ctx = PostContext("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        ctx.User = UserWithScopes("biz.tool.default");
        var checker = new FakeChecker { Allowed = false };

        SetChecker(ctx, checker);
        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });

        Assert.False(nextCalled);
        Assert.Equal(403, ctx.Response.StatusCode);
        Assert.DoesNotContain("insufficient_scope", ctx.Response.Headers["WWW-Authenticate"].ToString());
        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Contains("access_denied", body);
    }

    [Fact]
    public async Task Batch_request_checks_each_tool_call_and_unknown_tools_fail_closed()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var checker = new FakeChecker();

        // batch：一个缺 scope 的工具 + 一个正常工具 → 整体 403 点名缺的 scope
        var batch = "[{\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}},{\"method\":\"tools/call\",\"params\":{\"name\":\"tool_override\"}}]";
        var ctx = PostContext(batch);
        ctx.User = UserWithScopes("biz.tool.default");
        SetChecker(ctx, checker);
        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });
        Assert.Equal(403, ctx.Response.StatusCode);
        Assert.Contains("biz.tool.other", ctx.Response.Headers["WWW-Authenticate"].ToString());
        Assert.False(nextCalled);

        // 目录未收录的工具名：fail-closed 拒绝（防止 WithTools 注册了目录漏扫工具而绕过 RBAC/scope），且不带误导性 insufficient_scope 头
        nextCalled = false;
        var unknownCtx = PostContext("{\"method\":\"tools/call\",\"params\":{\"name\":\"not_registered\"}}");
        unknownCtx.User = UserWithScopes("biz.tool.default");
        SetChecker(unknownCtx, checker);
        await mw.InvokeAsync(unknownCtx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });
        Assert.False(nextCalled);
        Assert.Equal(403, unknownCtx.Response.StatusCode);
        Assert.DoesNotContain("insufficient_scope", unknownCtx.Response.Headers["WWW-Authenticate"].ToString());
        unknownCtx.Response.Body.Position = 0;
        Assert.Contains("access_denied", await new StreamReader(unknownCtx.Response.Body).ReadToEndAsync());

        // 非 MCP 路径：原样放行
        var otherPathCtx = PostContext("{\"method\":\"tools/call\",\"params\":{\"name\":\"not_registered\"}}", "/api/other");
        SetChecker(otherPathCtx, checker);
        await mw.InvokeAsync(otherPathCtx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task Non_json_content_type_does_not_bypass_tool_scope_check()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var ctx = PostContext("{\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        ctx.Request.ContentType = "application/octet-stream";
        ctx.User = UserWithScopes("other");
        SetChecker(ctx, null);

        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });

        Assert.False(nextCalled);
        Assert.Equal(403, ctx.Response.StatusCode);
        Assert.Contains("insufficient_scope", ctx.Response.Headers["WWW-Authenticate"].ToString());
    }

    [Fact]
    public async Task Oversized_body_is_rejected_with_413()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var ctx = PostContext("{\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        ctx.Request.ContentLength = 2 * 1024 * 1024;
        ctx.User = UserWithScopes("biz.tool.default");
        SetChecker(ctx, null);

        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ctx.Response.StatusCode);
        Assert.Equal(0, ctx.Request.Body.Position); // 回卷供后续处理
    }

    [Fact]
    public async Task Rbac_checker_exception_is_denied_fail_closed()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);
        var ctx = PostContext("{\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        ctx.User = UserWithScopes("biz.tool.default");
        SetChecker(ctx, new FakeChecker { ThrowOnCheck = true });

        await mw.InvokeAsync(ctx, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });

        Assert.False(nextCalled);
        Assert.Equal(403, ctx.Response.StatusCode);
        Assert.DoesNotContain("insufficient_scope", ctx.Response.Headers["WWW-Authenticate"].ToString());
        ctx.Response.Body.Position = 0;
        Assert.Contains("access_denied", await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Without_registered_rbac_plugin_only_oauth_scope_is_enforced()
    {
        var nextCalled = false;
        var mw = new McpToolAuthorizationMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpToolAuthorizationMiddleware>.Instance);

        var withScope = PostContext("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        withScope.User = UserWithScopes("biz.tool.default");
        SetChecker(withScope, null);
        await mw.InvokeAsync(withScope, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });
        Assert.True(nextCalled);

        nextCalled = false;
        var missingScope = PostContext("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"tool_default\"}}");
        missingScope.User = UserWithScopes("other");
        SetChecker(missingScope, null);
        await mw.InvokeAsync(missingScope, Catalog(), new MasaAuthMcpOptions { Path = "/mcp" });
        Assert.False(nextCalled);
        Assert.Equal(403, missingScope.Response.StatusCode);
        Assert.Contains("insufficient_scope", missingScope.Response.Headers["WWW-Authenticate"].ToString());
    }

    sealed class RecordingInnerResultHandler : IAuthorizationMiddlewareResultHandler
    {
        public int Calls { get; private set; }
        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
        {
            Calls++;
            context.Response.StatusCode = 418;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Result_handler_decorator_only_intercepts_authenticated_mcp_policy_forbidden()
    {
        var catalog = new McpToolScopeCatalog(new[] { typeof(McpToolScopeCatalogTests.ClassLevelScopeTools) });
        var inner = new RecordingInnerResultHandler();
        var decorator = new McpAuthorizationMiddlewareResultHandler(inner);

        var mcpPolicy = new AuthorizationPolicyBuilder()
            .AddRequirements(new McpResourceAccessRequirement(catalog.AllScopes))
            .Build();
        var normalPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

        // 已认证但缺 scope 的 MCP 策略 Forbidden → 403 insufficient_scope + 绝对 PRM 地址，不带误导性全量 scope 列表，不委托 inner
        var ctx1 = new DefaultHttpContext { User = UserWithScopes("other") };
        ctx1.Request.Scheme = "https";
        ctx1.Request.Host = new HostString("biz.example.com");
        ctx1.Request.PathBase = new PathString("/auth");
        await decorator.HandleAsync(_ => Task.CompletedTask, ctx1, mcpPolicy, PolicyAuthorizationResult.Forbid());
        Assert.Equal(403, ctx1.Response.StatusCode);
        var challenge = ctx1.Response.Headers["WWW-Authenticate"].ToString();
        Assert.Contains("error=\"insufficient_scope\"", challenge);
        Assert.Contains("resource_metadata=\"https://biz.example.com/auth/.well-known/oauth-protected-resource\"", challenge);
        Assert.DoesNotContain("scope=\"", challenge);
        Assert.Equal(0, inner.Calls);

        // 普通策略 Forbidden → 委托 inner
        await decorator.HandleAsync(_ => Task.CompletedTask, new DefaultHttpContext { User = UserWithScopes() }, normalPolicy, PolicyAuthorizationResult.Forbid());
        Assert.Equal(1, inner.Calls);

        // 未认证 MCP 策略 → 委托 inner（由 401 challenge 输出 resource_metadata）
        await decorator.HandleAsync(_ => Task.CompletedTask, new DefaultHttpContext(), mcpPolicy, PolicyAuthorizationResult.Forbid());
        Assert.Equal(2, inner.Calls);
    }
}

public class McpResourceRegistrationServiceTests
{
    static object CompletedTaskLike(Type returnType)
    {
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = returnType.GetGenericArguments()[0];
            var val = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(inner).Invoke(null, new[] { val })!;
        }
        return Activator.CreateInstance(returnType)!;
    }

    static IConnectionMultiplexer FakeRedis(List<HashEntry> writes)
    {
        var idb = StubProxy.Create<IDatabase>((method, args) =>
        {
            if (method.Name == "HashGetAllAsync")
                return (true, Task.FromResult(Array.Empty<HashEntry>()));
            if (method.Name == "HashSetAsync" && args != null)
            {
                foreach (var a in args) if (a is HashEntry[] arr) writes.AddRange(arr);
            }
            return (true, CompletedTaskLike(method.ReturnType));
        });
        var mux = StubProxy.Create<IConnectionMultiplexer>((method, _) =>
            (true, method.Name == nameof(IConnectionMultiplexer.GetDatabase) ? idb : CompletedTaskLike(method.ReturnType)));
        return mux;
    }

    static McpResourceRegistration SampleInput() => new()
    {
        Resource = "https://biz.example.com/mcp",
        DisplayName = "Biz MCP",
        Description = "测试业务 MCP",
        SystemId = "BizSystem",
        AppId = "biz-service",
        WebAppId = "biz-web",
        PermissionGroupCode = "mcp-biz",
        PermissionGroupName = "业务 MCP 授权",
        Scopes = new List<McpScopeRegistration>
        {
            new() { Name = "biz.read", DisplayName = "业务读取", Description = "读" },
            new() { Name = "biz.write", DisplayName = "业务写入", Description = "写" }
        }
    };

    static McpResourceRegistrationService NewService(AuthDbContext db, List<HashEntry> writes)
    {
        var eventBus = StubProxy.Create<Masa.BuildingBlocks.Dispatcher.Events.IEventBus>((method, _) =>
            method.Name == "PublishAsync" ? (true, Task.CompletedTask) : (false, null));
        var catalogSync = new McpResourceCatalogSyncService(db, FakeRedis(writes));
        return new McpResourceRegistrationService(db, eventBus, catalogSync);
    }

    [Fact]
    public async Task Register_projects_to_oauth_resource_and_rbac_and_is_idempotent()
    {
        using var sqlite = new SqliteAuthDb();
        var db = sqlite.Context;
        var writes = new List<HashEntry>();
        var service = NewService(db, writes);

        var first = await service.RegisterAsync(SampleInput());
        var second = await service.RegisterAsync(SampleInput());

        var scopes = db.Set<Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.ApiScope>().ToList();
        var resources = db.Set<Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.ApiResource>().ToList();
        Assert.Equal(2, scopes.Count);
        Assert.Single(resources);

        var resource = resources.Single();
        Assert.Contains(resource.Properties, p => p.Key == McpAuthProtocolConstants.ResourcePropertyKey && p.Value == "true");
        Assert.Equal(2, resource.ApiScopes.Count);

        var permissions = db.Set<Permission>().ToList();
        // 1 分组 Menu + 2 Element + 2 Api = 5 行权限，重复执行零新增
        Assert.Equal(5, permissions.Count);
        Assert.Equal(2, db.Set<PermissionRelation>().Count());

        var group = permissions.Single(p => p.Type == PermissionTypes.Menu);
        Assert.Equal("mcp-biz", group.Code);
        Assert.Equal("biz-web", group.AppId);
        Assert.Equal("", group.Url);
        Assert.Equal(2, permissions.Count(p => p.ParentId == group.Id));

        foreach (var code in new[] { "biz.read", "biz.write" })
        {
            Assert.Single(permissions, p => p.Type == PermissionTypes.Api && p.AppId == "biz-service" && p.Code == code);
            Assert.Single(permissions, p => p.Type == PermissionTypes.Element && p.AppId == "biz-web" && p.Code == code && p.ParentId == group.Id);
        }
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEmpty(writes);

        // 第二次无变化注册不得再次写 Redis 目录
        Assert.Single(writes, e => e.Name.ToString() == resource.Name);
    }

    [Fact]
    public async Task ReRegister_without_catalog_change_does_not_write_redis_catalog()
    {
        using var sqlite = new SqliteAuthDb();
        var db = sqlite.Context;
        var writes = new List<HashEntry>();
        var service = NewService(db, writes);
        var input = SampleInput();

        await service.RegisterAsync(input);
        Assert.NotEmpty(writes);

        writes.Clear();
        await service.RegisterAsync(input);
        Assert.Empty(writes);

        input.Scopes.Add(new McpScopeRegistration { Name = "biz.admin", DisplayName = "业务管理" });
        await service.RegisterAsync(input);
        Assert.NotEmpty(writes);
    }

    [Fact]
    public async Task ReRegister_with_new_scope_merges_scope_bindings_and_does_not_duplicate_elements()
    {
        using var sqlite = new SqliteAuthDb();
        var db = sqlite.Context;
        var service = NewService(db, new List<HashEntry>());
        var input = SampleInput();

        // 预置一个同 (SystemId, AppId, Code) 但未挂到分组下的 Element，验证幂等复用原行并补挂父级、补绑定，而不新建重复行
        var existingElement = new Permission(Guid.NewGuid(), "BizSystem", "biz-web", "业务读取", "biz.read", "", "", 1, PermissionTypes.Element);
        db.Set<Permission>().Add(existingElement);
        await db.SaveChangesAsync();

        await service.RegisterAsync(input);

        input.Scopes.Add(new McpScopeRegistration { Name = "biz.admin", DisplayName = "业务管理" });
        await service.RegisterAsync(input);

        Assert.Equal(3, db.Set<Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.ApiScope>().Count());
        Assert.Single(db.Set<Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.ApiResource>().ToList());
        var allPerms = db.Set<Permission>().ToList();
        var bizReadElements = allPerms.Where(p => p.AppId == "biz-web" && p.Code == "biz.read" && p.Type == PermissionTypes.Element).ToList();
        Assert.Single(bizReadElements);
        Assert.Equal(existingElement.Id, bizReadElements[0].Id);
        Assert.NotNull(bizReadElements[0].ParentId);
        Assert.Equal(3, db.Set<PermissionRelation>().Count());

        var resource = db.Set<Masa.BuildingBlocks.Authentication.OpenIdConnect.Domain.Entities.ApiResource>()
            .First();
        Assert.Equal(3, resource.ApiScopes.Count);
    }
}

