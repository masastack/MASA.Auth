// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using System.IdentityModel.Tokens.Jwt;
using Masa.Auth.Contracts.Admin.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Agents;
using Masa.Auth.Web.Sso.Infrastructure.Mcp;
using Newtonsoft.Json.Linq;

namespace Masa.Auth.Web.Sso.Infrastructure.Oidc;

/// <summary>
/// IS4 将 JSON claim 存为 <see cref="JObject"/>，IdentityModel 8 序列化时会错误展开；产出前转为 <see cref="JsonElement"/>（如 RFC 8693 act）。
/// 自主（client_credentials 绑定 Agent 且无用户 sub）令牌从共享 Redis 目录读取并注入 Agent 主体声明。
/// </summary>
public class JsonClaimTokenCreationService : DefaultTokenCreationService
{
    readonly IAgentCatalogClient _agentCatalog;
    readonly ILogger<DefaultTokenCreationService> _tokenLogger;

    public JsonClaimTokenCreationService(
        ISystemClock clock,
        IKeyMaterialService keys,
        IdentityServerOptions options,
        ILogger<DefaultTokenCreationService> logger,
        IAgentCatalogClient agentCatalog)
        : base(clock, keys, options, logger)
    {
        _agentCatalog = agentCatalog;
        _tokenLogger = logger;
    }

    protected override async Task<JwtPayload> CreatePayloadAsync(Token token)
    {
        var payload = await base.CreatePayloadAsync(token);

        foreach (var key in payload.Keys.ToList())
        {
            payload[key] = Normalize(payload[key]);
        }

        if (string.Equals(token.Type, "access_token", StringComparison.Ordinal)
            && !payload.ContainsKey("sub")
            && !string.IsNullOrEmpty(token.ClientId))
        {
            AgentCatalogEntry? agent = null;
            try
            {
                agent = await _agentCatalog.ResolveAsync(token.ClientId!);
            }
            catch (Exception ex)
            {
                // 普通 M2M client_credentials 绝不因目录 Redis 故障而签发失败（机器令牌可用性优先）
                _tokenLogger.LogWarning(ex, "Agent catalog lookup failed during token creation for client {ClientId}; issuing without agent claims", token.ClientId);
            }

            if (agent is { AgentEnabled: true })
            {
                payload["sub"] = agent.AgentId.ToString();
                payload["agent_id"] = agent.AgentId.ToString();
                payload["principal_type"] = McpTokenConstants.PrincipalTypeAgent;
            }
        }

        return payload;
    }

    internal static object Normalize(object value)
    {
        if (value is JToken token)
        {
            return ToJsonElement(token);
        }

        if (value is not string and System.Collections.IEnumerable items)
        {
            var list = items.Cast<object>().ToList();
            if (list.Any(item => item is JToken))
            {
                return list.Select(Normalize).ToList();
            }
        }

        return value;
    }

    static JsonElement ToJsonElement(JToken token)
    {
        using var document = JsonDocument.Parse(token.ToString(Newtonsoft.Json.Formatting.None));
        return document.RootElement.Clone();
    }
}
