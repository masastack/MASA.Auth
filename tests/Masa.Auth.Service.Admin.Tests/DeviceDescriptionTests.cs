// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using Masa.Auth.Contracts.Admin.Infrastructure.Constants;
using Xunit;

namespace Masa.Auth.Service.Admin.Tests;

/// <summary>
/// PersistedGrant.Description 里"设备标签 + 登录 IP"的线上约定（<see cref="DeviceDescription"/>）。
/// SSO 写、Admin 读，编码与解码是同一处定义；这里同时锚定两个方向和存量数据的兼容性：
/// 不带 IP 时输出必须与此前的纯标签格式逐字相同，已落库的存量行（不带 '|'）照旧读成"只有标签"。
/// </summary>
public class DeviceDescriptionTests
{
    [Theory]
    [InlineData("Chrome · Windows", null, "masa-device:Chrome · Windows")] // 无 IP：与此前的格式逐字相同
    [InlineData("Chrome · Windows", "", "masa-device:Chrome · Windows")]
    [InlineData("Chrome · Windows", "203.0.113.7", "masa-device:Chrome · Windows|203.0.113.7")]
    [InlineData("OkHttp · Android", "2001:db8::1", "masa-device:OkHttp · Android|2001:db8::1")]
    [InlineData(null, "203.0.113.7", "masa-device:|203.0.113.7")] // 没有可识别的标签，IP 仍然记录
    [InlineData("", "2001:db8::1", "masa-device:|2001:db8::1")]
    [InlineData(null, null, null)] // 什么都没有：不写 Description
    [InlineData("", "", null)]
    public void Format_EncodesLabelAndIp(string? label, string? ip, string? expected)
    {
        Assert.Equal(expected, DeviceDescription.Format(label, ip));
    }

    [Fact]
    public void Format_DropsTheSeparatorFromTheLabel_SoTheResultIsAlwaysParseable()
    {
        var text = DeviceDescription.Format("Evil|Label", "10.0.0.1");

        Assert.Equal("masa-device:EvilLabel|10.0.0.1", text);
        Assert.Equal(("EvilLabel", "10.0.0.1"), DeviceDescription.Parse(text));
    }

    [Theory]
    [InlineData("Chrome · Windows", "203.0.113.7")]
    [InlineData("Pixel 8 · Android", "2001:db8:85a3::8a2e:370:7334")]
    [InlineData("Chrome · Windows", null)]
    [InlineData(null, "198.51.100.4")]
    [InlineData(null, "::1")]
    public void Parse_IsTheInverseOfFormat(string? label, string? ip)
    {
        var parsed = DeviceDescription.Parse(DeviceDescription.Format(label, ip));

        Assert.Equal((label, ip), parsed);
    }

    [Theory]
    [InlineData("masa-device:Chrome · Windows", "Chrome · Windows", null)] // 存量行：没有 '|'，照旧读成标签
    [InlineData("masa-device:OkHttp", "OkHttp", null)]
    [InlineData("masa-device:", null, null)]
    [InlineData("masa-device:|", null, null)]
    [InlineData("masa-device:|203.0.113.7", null, "203.0.113.7")]
    [InlineData("masa-device:Chrome|", "Chrome", null)] // 空 IP
    [InlineData("masa-device:Chrome|203.0.113.7", "Chrome", "203.0.113.7")]
    public void Parse_ReadsLegacyAndNewRows(string description, string? label, string? ip)
    {
        Assert.Equal((label, ip), DeviceDescription.Parse(description));
    }

    [Theory]
    [InlineData("masa-device:Chrome|not-an-ip")] // Description 是自由文本列：不是 IP 的内容不能原样回显成"登录 IP"
    [InlineData("masa-device:Chrome|<script>alert(1)</script>")]
    [InlineData("masa-device:Chrome|1")] // IPAddress.TryParse 会把简写当成地址（0.0.0.1），写入端不会写出这种形态
    [InlineData("masa-device:Chrome|127.1")]
    [InlineData("masa-device:Chrome|203.0.113")]
    [InlineData("masa-device:Chrome|999.1.1.1")]
    public void Parse_RejectsAnIpPartThatIsNotAnIpAddress_ButKeepsTheLabel(string description)
    {
        var (label, ip) = DeviceDescription.Parse(description);

        Assert.Equal("Chrome", label);
        Assert.Null(ip);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Chrome · Windows|203.0.113.7")] // 没有 masa-device: 前缀：不是设备描述（其它用途的 Description 不能被误读）
    [InlineData("something else")]
    public void Parse_ReturnsNothingForDescriptionsThatAreNotDeviceDescriptions(string? description)
    {
        Assert.Equal(((string?)null, (string?)null), DeviceDescription.Parse(description));
    }

    [Fact]
    public void Parse_NormalizesTheIpToItsCanonicalText()
    {
        Assert.Equal("2001:db8::1", DeviceDescription.Parse("masa-device:|2001:0db8:0000:0000:0000:0000:0000:0001").Ip);
    }
}
