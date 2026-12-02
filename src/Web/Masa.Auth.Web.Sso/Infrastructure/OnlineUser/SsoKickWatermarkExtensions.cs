// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Microsoft.AspNetCore.Authentication.Cookies;

namespace Masa.Auth.Web.Sso.Infrastructure.OnlineUser;

/// <summary>
/// 踢人水位线在 SSO 侧的接线：
/// - 注册 <see cref="IKickWatermarkReader"/>：访问令牌侧（<c>UserProfileService.IsActiveAsync</c>）读水位线用，
///   与 Cookie 侧是同一份 Redis 数据；
/// - 注册 <see cref="IKickWatermarkWriter"/> 与 <see cref="ILogoutSessionTerminator"/>：用户主动登出时写 sid 水位线并删该会话的 grant；
/// - 把水位线挂到门户 Cookie 的校验管道上。
///
/// 为什么 Cookie 这一半用 PostConfigure 而不是 <c>AddCookie</c>：IS4 用
/// <c>AddCookie(IdentityServerConstants.DefaultCookieAuthenticationScheme)</c> 注册门户 Cookie，
/// 直接再 AddCookie 会覆盖原有配置（丢失 IS4 的 ExpireTimeSpan / SlidingExpiration 等），
/// 所以只能在其 options 最终化之后追加事件，并保留原有 <c>OnValidatePrincipal</c>。
/// </summary>
public static class SsoKickWatermarkExtensions
{
    public static IServiceCollection AddSsoKickWatermark(this IServiceCollection services)
    {
        services.AddSingleton<IKickWatermarkReader, RedisKickWatermarkReader>();
        services.AddSingleton<IKickWatermarkWriter, RedisKickWatermarkWriter>();
        // Scoped：依赖随请求作用域的 PersistedGrantDbContext
        services.AddScoped<ILogoutSessionTerminator, LogoutSessionTerminator>();

        services.PostConfigure<CookieAuthenticationOptions>(
            IdentityServerConstants.DefaultCookieAuthenticationScheme, options =>
            {
                var original = options.Events.OnValidatePrincipal;
                options.Events.OnValidatePrincipal = async context =>
                {
                    if (original != null)
                        await original(context);

                    // 签发时刻早于 online:kicked-at:* 的 Cookie 一律拒绝（语义见 SsoKickWatermark）
                    await SsoKickWatermark.RejectKickedSessionAsync(context);
                };
            });

        return services;
    }
}
