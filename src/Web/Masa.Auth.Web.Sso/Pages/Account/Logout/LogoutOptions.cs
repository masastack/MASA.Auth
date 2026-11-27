// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Web.Sso.Pages.Account.Logout;

public class LogoutOptions
{
    public static bool ShowLogoutPrompt = true;
    // 登出后自动回到客户端的 post_logout_redirect_uri（由 Loggedout 组件首次渲染后自行跳转，见 Loggedout.razor.cs）；
    // 为 false 时用户会停在"已登出"页手动点按钮。
    public static bool AutomaticRedirectAfterSignOut = true;
}