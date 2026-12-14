// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

namespace Masa.Auth.Web.Sso.Controllers;

[Microsoft.AspNetCore.Mvc.Route("[action]")]
[AllowAnonymous]
public class AccountController : Controller
{
    readonly IAuthClient _authClient;
    readonly IIdentityServerInteractionService _interaction;
    readonly IEventService _events;
    readonly I18n _i18n;
    readonly IUserSession _userSession;
    readonly ILogoutSessionTerminator _sessionTerminator;
    readonly ILogger<AccountController> _logger;

    public AccountController(
        IIdentityServerInteractionService interaction,
        IEventService events,
        IAuthClient authClient,
        I18n i18n,
        IUserSession userSession,
        ILogoutSessionTerminator sessionTerminator,
        ILogger<AccountController> logger)
    {
        _interaction = interaction;
        _events = events;
        _authClient = authClient;
        _i18n = i18n;
        _userSession = userSession;
        _sessionTerminator = sessionTerminator;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> Login([FromBody] LoginInputModel inputModel)
    {
        var returnUrl = inputModel.ReturnUrl;
        // check if we are in the context of an authorization request
        var context = await _interaction.GetAuthorizationContextAsync(returnUrl);
        try
        {
            UserModel? user = null;

            if (inputModel.PhoneLogin)
            {
                user = await _authClient.UserService.LoginByPhoneNumberAsync(new LoginByPhoneNumberModel
                {
                    PhoneNumber = inputModel.PhoneNumber,
                    Code = inputModel.SmsCode?.ToString() ?? throw new UserFriendlyException(_i18n.T("SmsRequired") ?? "SmsRequired"),
                    RegisterLogin = inputModel.RegisterLogin,
                    Environment = inputModel.Environment
                });
            }
            else
            {
                user = await _authClient.UserService.ValidateAccountAsync(new ValidateAccountModel
                {
                    Account = inputModel.Account,
                    Password = inputModel.Password,
                    LdapLogin = inputModel.LdapLogin,
                    Environment = inputModel.Environment
                });
            }

            if (user != null)
            {
                // only set explicit expiration here if user chooses "remember me". 
                // otherwise we rely upon expiration configured in cookie middleware.
                AuthenticationProperties? props = null;
                if (LoginOptions.AllowRememberLogin && inputModel.RememberLogin)
                {
                    props = new AuthenticationProperties
                    {
                        IsPersistent = true,
                        // "记住我"的时长来自 OnlineUserConsts.SsoCookieMaxLifetime：门户会话行 Expiration 与水位线 TTL 取同一个常量，
                        // 这样三者不会漂移（Cookie 比水位线久，被踢的 Cookie 会在水位线过期后重新生效）
                        ExpiresUtc = DateTimeOffset.UtcNow.Add(OnlineUserConsts.SsoCookieMaxLifetime)
                    };
                }

                var isuser = new IdentityServerUser(user!.Id.ToString())
                {
                    DisplayName = user.DisplayName
                };
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.USER_NAME, user.DisplayName));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.ACCOUNT, user.Account));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.ENVIRONMENT, inputModel.Environment));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.ROLES, JsonSerializer.Serialize(user.Roles.Select(r => r.Code))));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.CURRENT_TEAM, (user.CurrentTeamId ?? Guid.Empty).ToString()));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.STAFF, (user.StaffId ?? Guid.Empty).ToString()));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.PHONE_NUMBER, user.PhoneNumber ?? ""));
                isuser.AdditionalClaims.Add(new Claim(IdentityClaimConsts.EMAIL, user.Email ?? ""));

                //us sign in
                await HttpContext.SignInAsync(isuser, props);

                await _events.RaiseAsync(new UserLoginSuccessEvent(user.Name, user.Id.ToString(), user.DisplayName, clientId: context?.Client.ClientId));

                // Record login operation log (including client information)
                var loginDescription = inputModel.PhoneLogin
                    ? $"用户登录：使用手机号{inputModel.PhoneNumber}登录"
                    : $"用户登录：使用账号{inputModel.Account}登录";
                await RecordLoginOperationLogAsync(user, loginDescription, context?.Client.ClientId);

                // 此接口由登录页通过 XHR 调用，返回 302 会被 XHR 吞掉，浏览器不会导航；
                // 原生客户端的 LoadingPage 中转跳转交由 Blazor 端（LoginSection.LoginHandler）处理
                return Ok();
            }
        }
        catch (Exception ex)
        {
            if (ex is UserFriendlyException)
            {
                return Content(ex.Message);
            }
            else return Content(_i18n.T("UnknownException") ?? "UnknownException");
        }

        await _events.RaiseAsync(new UserLoginFailureEvent(inputModel.PhoneLogin ? inputModel.PhoneNumber : inputModel.Account,
                "invalid credentials", clientId: context?.Client.ClientId));
        return Content(_i18n.T("LoginValidateError") ?? "LoginValidateError");
    }

    /// <summary>
    /// Record login operation log (including client information)
    /// </summary>
    private async Task RecordLoginOperationLogAsync(UserModel user, string description, string? clientId)
    {
        try
        {
            var operationLogModel = new AddOperationLogModel(
                user.Id,
                user.DisplayName,
                OperationTypes.Login,
                DateTime.UtcNow,
                description,
                clientId);

            await _authClient.OperationLogService.AddLogAsync(operationLogModel);
        }
        catch (Exception ex)
        {
            // Logging failure should not affect login flow, only record errors
            _logger.LogError(ex, "Failed to record login operation log for user {UserId}", user.Id);
        }
    }

    /// <summary>
    /// 登出入口（GET）。这个地址任何站点都能让用户的浏览器访问（链接、图片、iframe、重定向），
    /// 所以用 Fetch Metadata 头挡掉跨站发起的导航（Sec-Fetch-Site: cross-site，ASVS 10.6.2）：
    /// 第三方站点放一个链接 / 图片就能强制登出用户的攻击面由它关闭。
    /// none（地址栏、书签）、same-origin、same-site 放行——所有正常登出流程
    /// （菜单、首页按钮、/connect/endsession 经 /account/logout 页发起的跳转）都是本站页面上发起的同源导航。
    /// 没有这个头的老浏览器（2019 年前）按放行处理，退化为旧行为（GET 可直接登出）。
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Logout(
        string logoutId = "",
        [FromHeader(Name = "Sec-Fetch-Site")] string? secFetchSite = null)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            // 没有登录态：没有会话可终止，直接回到"已登出"页
            return Redirect(LoggedOutUrl(logoutId));
        }

        if (secFetchSite == "cross-site")
        {
            // 跨站导航（第三方站点的链接 / 图片 / iframe）：不登出。用户仍处于登录态，回到首页
            return Redirect("/");
        }

        return await SignOutAndTerminateAsync(logoutId);
    }

    async Task<IActionResult> SignOutAndTerminateAsync(string? logoutId)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return Redirect(LoggedOutUrl(logoutId));
        }

        // 登出上下文必须在签出之前创建：它要从当前会话读取"哪些客户端登录过"，签出后就读不到了
        if (string.IsNullOrWhiteSpace(logoutId))
        {
            logoutId = await _interaction.CreateLogoutContextAsync();
        }
        var redirectUrl = LoggedOutUrl(logoutId);

        // 同样在签出之前取 sid 并终止这个浏览器会话（水位线 + 删 grant，含门户会话行），签出后事件上下文里已无法取 sid
        await TerminateSessionAsync(User.GetSubjectId(), await _userSession.GetSessionIdAsync());

        // delete local authentication cookie
        await HttpContext.SignOutAsync();

        foreach (var cookies in HttpContext.Request.Cookies)
        {
            if (cookies.Key == CookieKeyConfig.LangCookieKey)
                continue;

            HttpContext.Response.Cookies.Delete(cookies.Key);
        }

        // raise the logout event
        await _events.RaiseAsync(new UserLogoutSuccessEvent(User.GetSubjectId(), User.GetDisplayName()));

        // see if we need to trigger federated logout
        var idp = User.FindFirst(JwtClaimTypes.IdentityProvider)?.Value;

        // if it's a local login we can ignore this workflow
        if (idp != null && idp != IdentityServerConstants.LocalIdentityProvider)
        {
            // we need to see if the provider supports external logout
            if (await HttpContext.GetSchemeSupportsSignOutAsync(idp))
            {
                // this triggers a redirect to the external provider for sign-out
                return SignOut(new AuthenticationProperties { RedirectUri = redirectUrl }, idp);
            }
        }

        return Redirect(redirectUrl);
    }

    async Task TerminateSessionAsync(string subjectId, string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        try
        {
            await _sessionTerminator.TerminateAsync(subjectId, sessionId);
        }
        catch (Exception ex)
        {
            // 终止失败不能阻断登出：Cookie 照常签出，剩下的凭证靠过期或管理员踢人兜底
            _logger.LogError(ex, "Failed to terminate the browser session of subject {SubjectId} on logout", subjectId);
        }
    }

    static string LoggedOutUrl(string? logoutId)
        => $"/Account/Logout/Loggedout?logoutId={Uri.EscapeDataString(logoutId ?? string.Empty)}";
}
