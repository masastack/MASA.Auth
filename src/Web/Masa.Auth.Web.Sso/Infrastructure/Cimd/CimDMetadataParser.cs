// Copyright (c) MASA Stack All rights reserved.
// Licensed under the Apache License. See LICENSE.txt in the project root for license information.

using IdentityServer4.Models;

namespace Masa.Auth.Web.Sso.Infrastructure.Cimd;

public sealed record CimDParseResult(CimDCacheEntry? Entry, string? Error, string? JwksUriToFetch)
{
    public bool Succeeded => Error == null && Entry != null;

    /// <summary>元数据本身已合法，选定 private_key_jwt 且使用外链 jwks_uri，等待 Resolver 拉取 JWKS 后回填公钥。</summary>
    public bool NeedsJwks => Error == null && Entry != null && JwksUriToFetch != null;

    public static CimDParseResult Ok(CimDCacheEntry entry) => new(entry, null, null);

    public static CimDParseResult Fail(string error) => new(null, error, null);

    public static CimDParseResult Partial(CimDCacheEntry partialEntry, string jwksUri) => new(partialEntry, null, jwksUri);
}

/// <summary>
/// CIMD 元数据 JSON 字段与认证方法解析（纯函数，不发起网络请求，不写缓存）。
/// 解析规则对齐 CIMD -03 §4/§5/§6，并兼容 MCP 2026-07-28 示例中的单值 token_endpoint_auth_method 写法。
/// </summary>
public static class CimDMetadataParser
{
    const int MaxJsonDepth = 16;
    const int MaxRedirectUrisCount = 20;
    const int MaxClientNameLength = 200;

    static readonly HashSet<string> SupportedAuthMethods = new(StringComparer.Ordinal) { "private_key_jwt", "none" };

    public static CimDParseResult ParseMetadata(
        string json, string requestedClientIdUrl, string fetchUrl, IReadOnlyCollection<string> cimdScopeCeiling)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        }
        catch (JsonException)
        {
            return CimDParseResult.Fail("malformed JSON document");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CimDParseResult.Fail("root must be a JSON object");

            if (root.TryGetProperty("client_secret", out _) || root.TryGetProperty("client_secret_expires_at", out _))
                return CimDParseResult.Fail("client_secret properties are forbidden in CIMD");

            if (!root.TryGetProperty("client_id", out var cid) || cid.ValueKind != JsonValueKind.String)
                return CimDParseResult.Fail("missing string client_id");
            var clientIdValue = cid.GetString();
            if (!string.Equals(clientIdValue, requestedClientIdUrl, StringComparison.Ordinal)
                || !string.Equals(clientIdValue, fetchUrl, StringComparison.Ordinal))
                return CimDParseResult.Fail("client_id does not match requested/fetched URL exactly");

            if (!root.TryGetProperty("client_name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                return CimDParseResult.Fail("missing string client_name");
            var clientName = nameEl.GetString() ?? "";
            if (clientName.Length == 0 || clientName.Length > MaxClientNameLength)
                return CimDParseResult.Fail("client_name is empty or too long");

            if (!root.TryGetProperty("redirect_uris", out var redirectEl) || redirectEl.ValueKind != JsonValueKind.Array)
                return CimDParseResult.Fail("missing redirect_uris array");
            var redirectList = new List<string>();
            foreach (var item in redirectEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) return CimDParseResult.Fail("redirect_uris items must be strings");
                var uriStr = item.GetString() ?? "";
                if (!IsValidRedirectUri(uriStr)) return CimDParseResult.Fail($"invalid redirect_uri: {uriStr}");
                redirectList.Add(uriStr);
            }
            if (redirectList.Count == 0 || redirectList.Count > MaxRedirectUrisCount)
                return CimDParseResult.Fail("redirect_uris count invalid");

            if (!TryReadStringArray(root, "grant_types", out var declaredGrants, out var grantsError))
                return CimDParseResult.Fail(grantsError!);
            var effectiveGrants = declaredGrants ?? new List<string> { "authorization_code" };
            if (!effectiveGrants.Contains("authorization_code"))
                return CimDParseResult.Fail("grant_types intersection with supported types is empty (invalid_client)");

            if (!TryReadStringArray(root, "response_types", out var declaredResponses, out var respError))
                return CimDParseResult.Fail(respError!);
            var effectiveResponses = declaredResponses ?? new List<string> { "code" };
            if (!effectiveResponses.Contains("code"))
                return CimDParseResult.Fail("response_types intersection with supported types is empty (invalid_client)");

            if (!TryParseAuthMethods(root, out var declaredMethods, out var authError))
                return CimDParseResult.Fail(authError!);

            var intersection = declaredMethods.Where(SupportedAuthMethods.Contains).Distinct(StringComparer.Ordinal).ToList();
            if (intersection.Count == 0)
                return CimDParseResult.Fail("no supported token endpoint auth method declared (invalid_client; symmetric auth forbidden and never downgraded)");

            var hasJwks = root.TryGetProperty("jwks", out var jwksEl);
            var hasJwksUri = root.TryGetProperty("jwks_uri", out var jwksUriEl);
            if (hasJwks && hasJwksUri)
                return CimDParseResult.Fail("jwks and jwks_uri must not both be present");

            List<string> publicJwkJsons = new();
            if (hasJwks)
            {
                if (jwksEl.ValueKind != JsonValueKind.Object
                    || !jwksEl.TryGetProperty("keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Array)
                    return CimDParseResult.Fail("inline jwks must contain a 'keys' array");
                publicJwkJsons = ExtractValidPublicKeys(keysEl.EnumerateArray(), out var jwkError);
                if (jwkError != null) return CimDParseResult.Fail(jwkError);
                if (publicJwkJsons.Count == 0) return CimDParseResult.Fail("inline jwks contains no usable public keys");
            }

            string chosenAuthMethod;
            List<string> finalJwkSecrets = new();
            string? jwksUriToFetch = null;

            if (intersection.Contains("private_key_jwt"))
            {
                chosenAuthMethod = "private_key_jwt";
                if (hasJwks)
                {
                    finalJwkSecrets = publicJwkJsons;
                }
                else if (hasJwksUri)
                {
                    if (jwksUriEl.ValueKind != JsonValueKind.String || jwksUriEl.GetString() is not { Length: > 0 } jwksUri)
                        return CimDParseResult.Fail("jwks_uri must be a non-empty https URL");
                    if (!jwksUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        return CimDParseResult.Fail("jwks_uri must use https");
                    jwksUriToFetch = jwksUri;
                }
                else
                {
                    return CimDParseResult.Fail("private_key_jwt declared but neither jwks nor jwks_uri present");
                }
            }
            else
            {
                chosenAuthMethod = "none";
            }

            // AllowedScopes = 显式声明 scope ∩ 白名单上界；未声明/空声明时不默认给全部 ceiling（最小只给 openid），避免自声明扩大权限。
            var allowedScopes = new List<string>();
            if (root.TryGetProperty("scope", out var scopeEl))
            {
                if (scopeEl.ValueKind != JsonValueKind.String)
                    return CimDParseResult.Fail("scope must be a space-separated string");
                var docScopes = (scopeEl.GetString() ?? "")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.Ordinal);
                allowedScopes = cimdScopeCeiling.Where(docScopes.Contains).Distinct(StringComparer.Ordinal).ToList();
            }
            else if (cimdScopeCeiling.Contains("openid", StringComparer.Ordinal))
            {
                allowedScopes.Add("openid");
            }

            var entry = new CimDCacheEntry
            {
                ClientIdUrl = clientIdValue!,
                ClientName = clientName,
                TokenEndpointAuthMethod = chosenAuthMethod,
                RedirectUris = redirectList,
                JwkPublicJsonList = finalJwkSecrets,
                AllowedScopes = allowedScopes,
                GrantTypes = new List<string> { "authorization_code" }
            };

            return jwksUriToFetch != null
                ? CimDParseResult.Partial(entry, jwksUriToFetch)
                : CimDParseResult.Ok(entry);
        }
    }

    /// <summary>把 Resolver 拉回来的外链 JWKS 文档解析并填入缓存项公钥列表。</summary>
    public static CimDParseResult ApplyJwksDocument(CimDCacheEntry partialEntry, string jwksJson)
    {
        var keys = ExtractPublicJwksFromJwksDocument(jwksJson, out var error);
        if (error != null) return CimDParseResult.Fail(error);
        if (keys.Count == 0) return CimDParseResult.Fail("JWKS contains no usable public keys");

        partialEntry.JwkPublicJsonList = keys;
        return CimDParseResult.Ok(partialEntry);
    }

    public static List<string> ExtractPublicJwksFromJwksDocument(string json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            {
                error = "JWKS document must be an object containing 'keys' array";
                return new List<string>();
            }
            return ExtractValidPublicKeys(keys.EnumerateArray(), out error);
        }
        catch (JsonException ex)
        {
            error = "Malformed JWKS JSON: " + ex.Message;
            return new List<string>();
        }
    }

    static bool TryParseAuthMethods(JsonElement root, out List<string> methods, out string? error)
    {
        error = null;
        methods = new List<string>();

        var hasPlural = root.TryGetProperty("token_endpoint_auth_methods_supported", out var plural);
        var hasSingular = root.TryGetProperty("token_endpoint_auth_method", out var singular);

        string? singularValue = null;
        if (hasSingular)
        {
            if (singular.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(singular.GetString()))
            {
                error = "token_endpoint_auth_method must be a non-empty string";
                return false;
            }
            singularValue = singular.GetString();
        }

        List<string>? pluralValues = null;
        if (hasPlural)
        {
            if (plural.ValueKind != JsonValueKind.Array)
            {
                error = "token_endpoint_auth_methods_supported must be an array";
                return false;
            }
            pluralValues = new List<string>();
            foreach (var item in plural.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    error = "token_endpoint_auth_methods_supported items must be non-empty strings";
                    return false;
                }
                pluralValues.Add(item.GetString()!);
            }
            if (pluralValues.Count == 0)
            {
                error = "token_endpoint_auth_methods_supported must not be empty";
                return false;
            }
        }

        if (pluralValues != null && singularValue != null && !pluralValues.Contains(singularValue, StringComparer.Ordinal))
        {
            error = "token_endpoint_auth_method must be included in token_endpoint_auth_methods_supported";
            return false;
        }

        methods = pluralValues ?? (singularValue != null ? new List<string> { singularValue } : new List<string> { "none" });
        return true;
    }

    static bool TryReadStringArray(JsonElement root, string property, out List<string>? values, out string? error)
    {
        values = null;
        error = null;
        if (!root.TryGetProperty(property, out var el)) return true;

        if (el.ValueKind != JsonValueKind.Array)
        {
            error = $"{property} must be a string array";
            return false;
        }
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error = $"{property} items must be non-empty strings";
                return false;
            }
            list.Add(item.GetString()!);
        }
        values = list;
        return true;
    }

    static List<string> ExtractValidPublicKeys(IEnumerable<JsonElement> keyElements, out string? error)
    {
        error = null;
        var result = new List<string>();
        foreach (var keyEl in keyElements)
        {
            if (keyEl.ValueKind != JsonValueKind.Object)
            {
                error = "JWK entry must be an object";
                return new List<string>();
            }
            foreach (var privateProp in new[] { "d", "p", "q", "dp", "dq", "qi" })
            {
                if (keyEl.TryGetProperty(privateProp, out var priv) && priv.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(priv.GetString()))
                {
                    error = "private key material is not allowed in CIMD JWK";
                    return new List<string>();
                }
            }

            var kty = keyEl.TryGetProperty("kty", out var ktyEl) && ktyEl.ValueKind == JsonValueKind.String ? ktyEl.GetString() : null;
            if (kty == "RSA")
            {
                if (!keyEl.TryGetProperty("n", out var nEl) || nEl.ValueKind != JsonValueKind.String
                    || !keyEl.TryGetProperty("e", out var eEl) || eEl.ValueKind != JsonValueKind.String)
                {
                    error = "RSA JWK missing n or e";
                    return new List<string>();
                }
                try
                {
                    using var rsa = System.Security.Cryptography.RSA.Create();
                    rsa.ImportParameters(new System.Security.Cryptography.RSAParameters
                    {
                        Modulus = Base64UrlDecode(nEl.GetString()!),
                        Exponent = Base64UrlDecode(eEl.GetString()!)
                    });
                    if (rsa.KeySize < 2048)
                    {
                        error = "RSA JWK key size must be >= 2048";
                        return new List<string>();
                    }
                }
                catch (Exception)
                {
                    error = "RSA JWK parameters invalid";
                    return new List<string>();
                }
            }
            else if (kty == "EC")
            {
                var crv = keyEl.TryGetProperty("crv", out var crvEl) && crvEl.ValueKind == JsonValueKind.String ? crvEl.GetString() : null;
                if (crv is not ("P-256" or "P-384" or "P-521")
                    || !keyEl.TryGetProperty("x", out _) || !keyEl.TryGetProperty("y", out _))
                {
                    error = "EC JWK must be P-256/P-384/P-521 with x and y";
                    return new List<string>();
                }
            }
            else
            {
                error = $"unsupported JWK kty: {kty ?? "<missing>"}";
                return new List<string>();
            }

            if (keyEl.TryGetProperty("alg", out var algEl) && algEl.ValueKind == JsonValueKind.String
                && (algEl.GetString() ?? "").StartsWith("HS", StringComparison.OrdinalIgnoreCase))
            {
                error = "symmetric HMAC JWK alg is forbidden";
                return new List<string>();
            }

            result.Add(keyEl.GetRawText());
        }
        return result;
    }

    static byte[] Base64UrlDecode(string s)
    {
        var normalized = s.Replace('-', '+').Replace('_', '/');
        switch (normalized.Length % 4)
        {
            case 2: normalized += "=="; break;
            case 3: normalized += "="; break;
        }
        return Convert.FromBase64String(normalized);
    }

    static bool IsValidRedirectUri(string uriStr)
    {
        if (string.IsNullOrWhiteSpace(uriStr)) return false;
        if (!Uri.TryCreate(uriStr, UriKind.Absolute, out var uri)) return false;
        if (!string.IsNullOrEmpty(uri.Fragment) || uriStr.Contains('#')) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host.Trim('[', ']');
        var isLoopback = host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                         || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                         || host.Equals("::1", StringComparison.OrdinalIgnoreCase);
        if (isLoopback) return uri.Scheme == "http";
        return uri.Scheme == "https";
    }
}

/// <summary>
/// CIMD 正缓存对象（JSON 存 Redis）。只缓存校验通过的有效文档，绝不缓存错误或畸形文档（MUST NOT 负缓存）。
/// 认证方式选择结果固定在此对象内，authorize 与 token 两阶段读取同一结论。
/// </summary>
public sealed class CimDCacheEntry
{
    public string ClientIdUrl { get; set; } = "";

    public string ClientName { get; set; } = "";

    /// <summary>"none" 或 "private_key_jwt"。</summary>
    public string TokenEndpointAuthMethod { get; set; } = "none";

    public List<string> RedirectUris { get; set; } = new();

    /// <summary>选为 private_key_jwt 时，清洗后的公钥 JWK JSON 列表（每条对应一个 Secret Type="JWK"）。</summary>
    public List<string> JwkPublicJsonList { get; set; } = new();

    public List<string> AllowedScopes { get; set; } = new();

    public List<string> GrantTypes { get; set; } = new() { "authorization_code" };

    /// <summary>每次返回全新的 IS4 Client 实例（避免跨请求共享可变引用被修改）。</summary>
    public Client ToIs4Client()
    {
        var isPrivateKeyJwt = TokenEndpointAuthMethod == "private_key_jwt";
        var client = new Client
        {
            ClientId = ClientIdUrl,
            ClientName = ClientName,
            ClientUri = "",
            LogoUri = "",
            Enabled = true,
            ProtocolType = "oidc",
            RequireClientSecret = isPrivateKeyJwt,
            RequirePkce = true,
            AllowPlainTextPkce = false,
            AllowedGrantTypes = new List<string> { "authorization_code" },
            AllowedScopes = new List<string>(AllowedScopes),
            RedirectUris = new List<string>(RedirectUris),
            RequireConsent = true,
            // IS4 DefaultConsentService 原生行为：AllowRememberConsent=false → RequiresConsent 恒 true、UpdateConsent 直接不写持久同意
            AllowRememberConsent = false,
            AllowOfflineAccess = false,
            AccessTokenLifetime = Masa.Auth.Contracts.Admin.Infrastructure.Constants.AgentAuthRedisKeys.DefaultAgentAccessTokenLifetimeSeconds,
            AccessTokenType = AccessTokenType.Jwt,
            IncludeJwtId = true,
            UpdateAccessTokenClaimsOnRefresh = false,
            AllowAccessTokensViaBrowser = false,
            AlwaysSendClientClaims = false,
            ClientSecrets = isPrivateKeyJwt
                ? JwkPublicJsonList.Select(j => new IdentityServer4.Models.Secret { Type = IdentityServerConstants.SecretTypes.JsonWebKey, Value = j }).ToList()
                : new List<IdentityServer4.Models.Secret>(),
            Properties = new Dictionary<string, string>()
        };
        CimDClientMarker.MarkDynamicCimd(client);
        return client;
    }
}
