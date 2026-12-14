// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.Net;
using System.Net.Sockets;

namespace Masa.Auth.Contracts.Admin.Infrastructure.Constants;

/// <summary>
/// <c>auth.PersistedGrant.Description</c> 里的"设备描述"：SSO 登录时写，Admin 在线用户列表读。
/// 这是两个进程之间的线上约定，编码与解码只定义在这里，不能各写各的：
/// <code>
/// masa-device:{标签}              只有设备标签（没有可信的来源地址，或存量行）
/// masa-device:{标签}|{ip}         标签 + 登录时刻的来源 IP
/// masa-device:|{ip}               没有可识别的设备标签，只有 IP
/// </code>
/// 不改表结构：Description 列是 <c>nvarchar(200)</c>，标签最长约 70 个字符、IPv6 文本最长 45 个字符，
/// 连前缀和分隔符总长约 130，放得下。标签只由固定词和过滤后的机型（字母、数字、空格、<c>-_.</c>）组成，不含 <c>|</c>，
/// 所以解析时按**最后一个** <c>|</c> 拆开即可无歧义；不带 <c>|</c> 的存量行照旧读成"只有标签"。
/// IP 是登录时刻的值，refresh_token 续期沿用同一份 Description，不会更新。
/// </summary>
public static class DeviceDescription
{
    /// <summary>标签与 IP 之间的分隔符。</summary>
    public const char IpSeparator = '|';

    /// <summary>
    /// 编码。标签与 IP 都没有时返回 null（不写 Description）；没有 IP 时输出与此前的纯标签格式完全一致。
    /// 标签里的分隔符会被丢弃（正常标签不含它，这里只是保证编码结果永远可解析）。
    /// </summary>
    /// <param name="label">设备标签，如 <c>Chrome · Windows</c>；空表示没有可识别的标签。</param>
    /// <param name="ip">来源 IP 的文本形式（IPv4 映射地址请先转成 IPv4）；空表示没有。</param>
    public static string? Format(string? label, string? ip)
    {
        label = string.IsNullOrEmpty(label) ? null : label.Replace(IpSeparator.ToString(), string.Empty);
        var hasIp = !string.IsNullOrEmpty(ip);
        if (label is not { Length: > 0 } && !hasIp)
        {
            return null;
        }

        return hasIp
            ? $"{OnlineUserConsts.DeviceDescriptionPrefix}{label}{IpSeparator}{ip}"
            : OnlineUserConsts.DeviceDescriptionPrefix + label;
    }

    /// <summary>
    /// 解码。不是设备描述（没有前缀，或为空）→ 两项都是 null；标签为空串 → null；
    /// IP 部分不是合法的 IP 文本 → null（Description 是自由文本列，不能把任意内容原样回显成"登录 IP"）。
    /// </summary>
    public static (string? Label, string? Ip) Parse(string? description)
    {
        if (description is null || !description.StartsWith(OnlineUserConsts.DeviceDescriptionPrefix, StringComparison.Ordinal))
        {
            return (null, null);
        }

        var body = description[OnlineUserConsts.DeviceDescriptionPrefix.Length..];
        var separator = body.LastIndexOf(IpSeparator);
        if (separator < 0)
        {
            return (NullIfEmpty(body), null);
        }

        return (NullIfEmpty(body[..separator]), ParseIp(body[(separator + 1)..]));
    }

    static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    static string? ParseIp(string text)
    {
        if (!IPAddress.TryParse(text, out var address))
        {
            return null;
        }

        // IPAddress.TryParse 把 "1"（= 0.0.0.1）、"127.1" 这类简写也当成地址，但那不是写入端会写出来的形态：
        // IPv4 只认四段完整写法，IPv6 必须带冒号
        var complete = address.AddressFamily == AddressFamily.InterNetworkV6
            ? text.Contains(':')
            : text.Count(c => c == '.') == 3;
        return complete ? address.ToString() : null;
    }
}
