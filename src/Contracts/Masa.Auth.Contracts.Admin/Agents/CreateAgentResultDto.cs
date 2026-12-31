// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

namespace Masa.Auth.Contracts.Admin.Agents;

public class CreateAgentResultDto
{
    public AgentDetailDto Agent { get; set; } = new();

    /// <summary>仅自动创建 Client 且本次生成了共享密钥时返回一次明文，后续不再可读。</summary>
    public string? GeneratedClientSecret { get; set; }
}
