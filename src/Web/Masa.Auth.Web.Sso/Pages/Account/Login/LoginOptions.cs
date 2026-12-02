// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Web.Sso.Pages.Account.Login;

public class LoginOptions
{
    public static bool AllowLocalLogin = true;
    public static bool AllowRememberLogin = true;
    // "记住我"的时长不在这里：它与门户会话行 TTL、踢人水位线 TTL 的下限必须同源，统一来自 OnlineUserConsts.SsoCookieMaxLifetime
    public static string InvalidCredentialsErrorMessage = "Invalid username or password";
    public static readonly string PhoneRegular = @"^\s{0}$|^((\+86)|(86))?(1[3-9][0-9])\d{8}$";
    public static readonly string EmailRegular = @"^\s{0}$|^\w+([-+.]\w+)*@\w+([-.]\w+)*\.\w+([-.]\w+)*$";
    public static readonly string PasswordRegular = @"^\s{0}$|^\S*(?=\S{6,})(?=\S*\d)(?=\S*[A-Za-z])\S*$";
    public static readonly string IdCard = "^\\s{0}$|(^\\d{15}$)|(^\\d{17}([0-9]|X|x)$)";
    public static readonly int GetEmailCodeInterval = 60;
    public static readonly int CodeMaximum = 999999;
    public static readonly int CodeMinimum = 100000;
}