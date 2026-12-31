#requires -Version 5.1
<#
.SYNOPSIS
    MASA.Auth Agent 身份与 MCP OAuth 2.1 本地协议验收脚本（Windows PowerShell 5.1 / PowerShell 7 兼容）。

.DESCRIPTION
    覆盖：
      1. SSO AS 元数据（RFC 8414）/ OIDC discovery / Admin PRM（RFC 9728）与未认证 /mcp 401 挑战
      2. Agent client_credentials 换票（resource → aud、三类 mcp.auth.* scope、主体 claim、分钟级寿命）
      3. /mcp initialize → tools/list → tools/call，scope step-up 403 insufficient_scope，RBAC 403 access_denied/放行
      4. OBO token-exchange（RFC 8693 delegation，可选：需来源 Client 与测试账号）
      5. Agent 令牌撤销水位线（api/agent/{id}/revoke）后旧 JWT 立即 401 且 Agent 可重新换票、停用/启用联动（可选：需 -AdminAccessToken 与 -AgentId，脚本 finally 自动恢复启用；
         立即 401 需 Admin 已配置标准内省凭据 IdentityServer:IntrospectionClientId / IntrospectionClientSecret；未配置内省时 /mcp 只做本地 JWT 验签，旧令牌在自然过期前仍有效）

    纯离线自检（不需要启动任何服务）：pwsh -File scripts/verify-agent-mcp.ps1 -SelfTest

.NOTES
    不加 DPoP / TokenProtection / 来源客户端白名单：当前版本不支持 DPoP，OBO 回源用户状态已改为复用踢人水位线。
    撤销模型收敛为「短 TTL（默认 300s）+ 用户踢人水位线 + Agent revoked-at 水位线」，不实现 JWT 单 token 黑名单；
    /connect/revocation 仅撤销 refresh / reference token，撤销 JWT access_token 不会使其提前失效。
    客户端认证使用 HTTP Basic（client_secret_basic）。脚本不会打印 secret 与完整 token 明文。
#>
[CmdletBinding()]
param(
    [string]$SsoBaseUrl = "https://localhost:18201",
    [string]$AdminBaseUrl = "https://localhost:18102",
    [string]$AgentClientId = "",
    [string]$AgentClientSecret = "",
    [string]$SourceClientId = "",
    [string]$SourceClientSecret = "",
    [string]$Username = "",
    [string]$Password = "",
    [string]$AdminAccessToken = "",
    [string]$AgentId = "",
    [switch]$SelfTest,
    [bool]$AllowSelfSignedCertificate = $true
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Set-StrictMode -Version 2.0
$ErrorActionPreference = "Stop"

$script:Passed = 0
$script:Failed = 0
$script:Skipped = 0

function Write-Pass([string]$Name, [string]$Detail = "") {
    $script:Passed++
    if ($Detail) { Write-Host ("[PASS] {0} ({1})" -f $Name, $Detail) -ForegroundColor Green }
    else { Write-Host ("[PASS] {0}" -f $Name) -ForegroundColor Green }
}
function Write-Fail([string]$Name, [string]$Detail = "") {
    $script:Failed++
    if ($Detail) { Write-Host ("[FAIL] {0} :: {1}" -f $Name, $Detail) -ForegroundColor Red }
    else { Write-Host ("[FAIL] {0}" -f $Name) -ForegroundColor Red }
}
function Write-Skip([string]$Name, [string]$Reason) {
    $script:Skipped++
    Write-Host ("[SKIP] {0} ({1})" -f $Name, $Reason) -ForegroundColor Yellow
}

# ---------------- 基础编码与 JWT 工具 ----------------

function ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Convert-From-Base64Url([string]$Text) {
    $s = $Text.Replace('-', '+').Replace('_', '/')
    switch ($s.Length % 4) {
        2 { $s += '==' }
        3 { $s += '=' }
    }
    return [Convert]::FromBase64String($s)
}

function Read-JwtPayload([string]$Jwt) {
    $parts = $Jwt.Split('.')
    if ($parts.Length -lt 2) { throw "Not a JWT" }
    $json = [System.Text.Encoding]::UTF8.GetString((Convert-From-Base64Url $parts[1]))
    return $json | ConvertFrom-Json
}

function Get-ClaimValues($Claims, [string]$Name) {
    if ($null -eq $Claims) { return @() }
    $prop = $Claims.PSObject.Properties[$Name]
    if ($null -eq $prop) { return @() }
    if ($prop.Value -is [System.Array]) { return @($prop.Value) }
    return @($prop.Value)
}

function Get-ActSub($Claims) {
    $act = @(Get-ClaimValues $Claims "act")
    if ($act.Count -eq 0) { return $null }
    $v = $act[0]
    if ($v -is [string]) {
        try { $v = $v | ConvertFrom-Json } catch { return $null }
    }
    if ($null -eq $v) { return $null }
    $p = $v.PSObject.Properties["sub"]
    if ($null -eq $p) { return $null }
    return [string]$p.Value
}

function ConvertFrom-JsonSafe([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    try { return $Text | ConvertFrom-Json } catch { return $null }
}

function Get-HeaderValue($Headers, [string]$Name) {
    if ($null -eq $Headers) { return "" }
    foreach ($key in $Headers.Keys) {
        if ([string]::Equals([string]$key, $Name, [System.StringComparison]::OrdinalIgnoreCase)) {
            $val = $Headers[$key]
            if ($val -is [System.Array]) { return ($val -join ", ") }
            return [string]$val
        }
    }
    return ""
}

# ---------------- HTTP 封装 ----------------

if ($AllowSelfSignedCertificate) {
    try {
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = { param($s, $c, $ch, $e) return $true }
    } catch { }
}

function Invoke-Api {
    param(
        [string]$Method = "GET",
        [string]$Url,
        [string]$Body = $null,
        [string]$ContentType = $null,
        [hashtable]$Headers = @{}
    )
    $reqParams = @{
        Uri = $Url
        Method = $Method
        UseBasicParsing = $true
        TimeoutSec = 20
        Headers = $Headers
    }
    if ($PSVersionTable.PSVersion.Major -ge 7 -and $AllowSelfSignedCertificate) {
        $reqParams["SkipCertificateCheck"] = $true
    }
    if ($null -ne $Body) { $reqParams["Body"] = $Body }
    if (-not [string]::IsNullOrEmpty($ContentType)) { $reqParams["ContentType"] = $ContentType }

    try {
        $resp = Invoke-WebRequest @reqParams
        $text = [string]$resp.Content
        return [pscustomobject]@{
            StatusCode = [int]$resp.StatusCode
            Headers    = $resp.Headers
            RawBody    = $text
            Json       = (ConvertFrom-JsonSafe $text)
        }
    }
    catch {
        $reply = $_.Exception.Response
        if ($null -eq $reply) {
            return [pscustomobject]@{ StatusCode = 0; Headers = @{}; RawBody = $_.Exception.Message; Json = $null }
        }
        try {
            $status = [int]$reply.StatusCode
            $stream = $reply.GetResponseStream()
            if ($null -ne $stream) {
                $reader = New-Object System.IO.StreamReader($stream)
                $errBody = $reader.ReadToEnd()
            } else {
                $errBody = ""
            }
            $h = @{}
            foreach ($k in $reply.Headers.AllKeys) { $h[$k] = $reply.Headers[$k] }
            return [pscustomobject]@{
                StatusCode = $status
                Headers    = $h
                RawBody    = $errBody
                Json       = (ConvertFrom-JsonSafe $errBody)
            }
        }
        catch {
            return [pscustomobject]@{ StatusCode = 0; Headers = @{}; RawBody = $_.Exception.Message; Json = $null }
        }
    }
}

function ConvertTo-FormBody([hashtable]$Pairs) {
    $parts = @()
    foreach ($key in $Pairs.Keys) {
        $val = $Pairs[$key]
        if ($null -eq $val) { continue }
        $parts += ([System.Uri]::EscapeDataString([string]$key) + "=" + [System.Uri]::EscapeDataString([string]$val))
    }
    return ($parts -join "&")
}

function Get-BasicAuthHeader([string]$ClientId, [string]$ClientSecret) {
    $raw = [System.Text.Encoding]::UTF8.GetBytes(($ClientId + ":" + $ClientSecret))
    return "Basic " + [Convert]::ToBase64String($raw)
}

function Invoke-TokenRequest([hashtable]$Pairs, [string]$ClientId, [string]$ClientSecret) {
    $headers = @{ "Accept" = "application/json" }
    if (-not [string]::IsNullOrEmpty($ClientSecret)) {
        $headers["Authorization"] = Get-BasicAuthHeader $ClientId $ClientSecret
    }
    return Invoke-Api -Method "POST" -Url "$($script:TokenEndpoint)" -Body (ConvertTo-FormBody $Pairs) -ContentType "application/x-www-form-urlencoded" -Headers $headers
}

function Invoke-McpRpc {
    param(
        [string]$McpResourceUrl,
        [string]$Method,
        [string]$ParamsJson = "{}",
        [string]$AccessToken = "",
        [int]$Id = 1,
        [string]$SessionId = "",
        [string]$ProtocolVersion = ""
    )
    $headers = @{ "Accept" = "application/json, text/event-stream" }
    if (-not [string]::IsNullOrEmpty($AccessToken)) {
        $headers["Authorization"] = "Bearer " + $AccessToken
    }
    if (-not [string]::IsNullOrEmpty($SessionId)) {
        $headers["Mcp-Session-Id"] = $SessionId
    }
    if (-not [string]::IsNullOrEmpty($ProtocolVersion)) {
        $headers["MCP-Protocol-Version"] = $ProtocolVersion
    }
    if ($Id -ge 0) {
        $body = '{"jsonrpc":"2.0","id":' + $Id + ',"method":"' + $Method + '","params":' + $ParamsJson + '}'
    } else {
        $body = '{"jsonrpc":"2.0","method":"' + $Method + '","params":' + $ParamsJson + '}'
    }
    $res = Invoke-Api -Method "POST" -Url $McpResourceUrl -Body $body -ContentType "application/json" -Headers $headers
    $rpc = $null
    if ($res.StatusCode -eq 200 -and $res.RawBody) {
        $bodyText = $res.RawBody
        if ($bodyText -match "(?m)^data:\s*(.+)$") { $bodyText = $Matches[1] }
        $rpc = ConvertFrom-JsonSafe $bodyText
        if ($null -eq $rpc) {
            foreach ($line in ($res.RawBody -split "`n")) {
                $t = $line.Trim()
                if ($t.StartsWith("data:")) {
                    $candidate = ConvertFrom-JsonSafe $t.Substring(5).Trim()
                    if ($null -ne $candidate) { $rpc = $candidate; break }
                }
            }
        }
    }
    return [pscustomobject]@{
        StatusCode = $res.StatusCode
        Headers    = $res.Headers
        RawBody    = $res.RawBody
        Rpc        = $rpc
        SessionId  = (Get-HeaderValue $res.Headers "Mcp-Session-Id")
    }
}

function Get-RpcText($Rpc) {
    if ($null -eq $Rpc -or $null -eq $Rpc.result -or $null -eq $Rpc.result.content) { return "" }
    $parts = @()
    foreach ($c in @($Rpc.result.content)) {
        if ($c.type -eq "text") { $parts += [string]$c.text }
    }
    return ($parts -join "`n")
}

function Initialize-McpSession([string]$McpResourceUrl, [string]$AccessToken, [string]$Tag = "") {
    $init = Invoke-McpRpc -McpResourceUrl $McpResourceUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"masa-auth-verify","version":"1.0.0"}}' -AccessToken $AccessToken -Id 1
    if ($init.StatusCode -ne 200 -or $null -eq $init.Rpc -or $null -ne $init.Rpc.PSObject.Properties["error"]) {
        return [pscustomobject]@{ Ok = $false; Init = $init; SessionId = ""; ProtocolVersion = "2025-06-18" }
    }
    $pv = "2025-06-18"
    if ($init.Rpc.result -and $init.Rpc.result.PSObject.Properties["protocolVersion"]) { $pv = [string]$init.Rpc.result.protocolVersion }
    $sid = $init.SessionId
    $null = Invoke-McpRpc -McpResourceUrl $McpResourceUrl -Method "notifications/initialized" -ParamsJson "{}" -AccessToken $AccessToken -Id -1 -SessionId $sid -ProtocolVersion $pv
    return [pscustomobject]@{ Ok = $true; Init = $init; SessionId = $sid; ProtocolVersion = $pv }
}

function Invoke-SelfTest {
    Write-Host "=== SelfTest (offline helpers) ===" -ForegroundColor Cyan
    if ((Convert-From-Base64Url (ConvertTo-Base64Url ([byte[]](1, 2, 3))))[0] -ne 1) { throw "base64url roundtrip failed" }
    $claims = '{"sub":"u1","scope":"mcp.auth.user.read mcp.auth.role.read","act":{"sub":"a1"}}' | ConvertFrom-Json
    if ((Get-ActSub $claims) -ne "a1") { throw "Get-ActSub failed" }
    $scopes = @(Get-ClaimValues $claims "scope")
    if (-not ($scopes -join " ").Contains("mcp.auth.role.read")) { throw "scope parsing failed" }
    $form = ConvertTo-FormBody @{ grant_type = "client_credentials"; scope = "mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read" }
    if (-not $form.Contains("grant_type=client_credentials")) { throw "form encoding failed" }
    Write-Host "SelfTest OK" -ForegroundColor Green
}

if ($SelfTest) {
    Invoke-SelfTest
    exit 0
}

# ---------------- 主流程 ----------------

$script:TokenEndpoint = "$($SsoBaseUrl.TrimEnd('/'))/connect/token"
$allScopes = "mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read"
$mcpResource = ""
$mcpUrl = "$($AdminBaseUrl.TrimEnd('/'))/mcp"

try {
    # ---- 1. 元数据、PRM 与未认证挑战 ----
    Write-Host "`n--- 1. 元数据与未认证挑战 ---" -ForegroundColor Cyan
    $asMeta = Invoke-Api -Url "$($SsoBaseUrl.TrimEnd('/'))/.well-known/oauth-authorization-server"
    if ($asMeta.StatusCode -eq 200 -and $null -ne $asMeta.Json) {
        $cimd = $false; $iss = $false
        if ($asMeta.Json.PSObject.Properties["client_id_metadata_document_supported"]) { $cimd = [bool]$asMeta.Json.client_id_metadata_document_supported }
        if ($asMeta.Json.PSObject.Properties["authorization_response_iss_parameter_supported"]) { $iss = [bool]$asMeta.Json.authorization_response_iss_parameter_supported }
        if ($cimd -and $iss) { Write-Pass "RFC 8414 元数据含 CIMD / RFC 9207 声明" }
        else { Write-Fail "RFC 8414 元数据缺少 CIMD / RFC 9207 声明" $asMeta.RawBody }
        if ($asMeta.Json.PSObject.Properties["token_endpoint"] -and $asMeta.Json.token_endpoint) { $script:TokenEndpoint = [string]$asMeta.Json.token_endpoint }
    } else {
        Write-Fail "GET /.well-known/oauth-authorization-server 失败" ("HTTP " + $asMeta.StatusCode + ": " + $asMeta.RawBody)
        throw "SSO unreachable"
    }

    $oidc = Invoke-Api -Url "$($SsoBaseUrl.TrimEnd('/'))/.well-known/openid-configuration"
    if ($oidc.StatusCode -eq 200) { Write-Pass "OIDC discovery 可访问" } else { Write-Fail "OIDC discovery 不可访问" ("HTTP " + $oidc.StatusCode) }

    $prm = Invoke-Api -Url "$($AdminBaseUrl.TrimEnd('/'))/.well-known/oauth-protected-resource"
    if ($prm.StatusCode -eq 200 -and $null -ne $prm.Json) {
        $mcpResource = [string]$prm.Json.resource
        $prmScopes = @($prm.Json.scopes_supported)
        $missingScopes = @("mcp.auth.user.read", "mcp.auth.role.read", "mcp.auth.permission.read") | Where-Object { $prmScopes -notcontains $_ }
        if ($mcpResource -and $missingScopes.Count -eq 0) { Write-Pass "PRM 返回 resource 与三类 scope" ("resource=" + $mcpResource) }
        else { Write-Fail "PRM 缺少 resource 或新 scope" ("resource=" + $mcpResource + ", scopes=" + ($prmScopes -join ",")) }
        $authServers = @($prm.Json.authorization_servers)
        if ($authServers.Count -gt 0) { Write-Pass "PRM 声明 authorization_servers" ($authServers -join ",") }
    } else {
        Write-Fail "PRM 端点不可访问" ("HTTP " + $prm.StatusCode + ": " + $prm.RawBody)
    }
    if (-not $mcpResource) { throw "PRM resource missing" }

    $anon = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"verify-anon","version":"1"}}' -Id 1
    $www = Get-HeaderValue $anon.Headers "WWW-Authenticate"
    if ($anon.StatusCode -eq 401 -and $www -match "resource_metadata") { Write-Pass "未认证 /mcp 返回 401 且 WWW-Authenticate 含 resource_metadata" }
    else { Write-Fail "未认证 /mcp 挑战不符合预期" ("HTTP " + $anon.StatusCode + ", WWW-Authenticate=" + $www) }

    # ---- 2. Agent client_credentials、/mcp 工具与 scope step-up ----
    Write-Host "`n--- 2. Agent client_credentials 与 /mcp ---" -ForegroundColor Cyan
    if ([string]::IsNullOrEmpty($AgentClientId) -or [string]::IsNullOrEmpty($AgentClientSecret)) {
        Write-Skip "Agent 换票 / MCP 工具 / scope step-up" "未提供 -AgentClientId 与 -AgentClientSecret（可在管理端创建 Agent 后获取一次性 secret）"
    } else {
        $ccPairs = @{
            grant_type = "client_credentials"
            scope      = $allScopes
            resource   = $mcpResource
        }
        $ccRes = Invoke-TokenRequest -Pairs $ccPairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
        if ($ccRes.StatusCode -eq 200 -and $null -ne $ccRes.Json -and $ccRes.Json.PSObject.Properties["access_token"]) {
            $accessToken = [string]$ccRes.Json.access_token
            Write-Pass "Agent client_credentials 换票成功"
            $payload = Read-JwtPayload $accessToken
            $tokenType = [string]$ccRes.Json.token_type
            if ($tokenType -eq "Bearer") { Write-Pass "token_type=Bearer" } else { Write-Fail "token_type 应为 Bearer" $tokenType }
            $subs = @(Get-ClaimValues $payload "sub")
            $agentIds = @(Get-ClaimValues $payload "agent_id")
            $ptypes = @(Get-ClaimValues $payload "principal_type")
            if ($subs.Count -gt 0 -and $agentIds.Count -gt 0 -and $subs[0] -eq $agentIds[0] -and $ptypes -contains "agent") {
                Write-Pass "自主 token 主体正确：sub=agent_id、principal_type=agent" ("agent_id=" + $agentIds[0])
            } else { Write-Fail "自主 token 主体 claim 不正确" ("sub=" + ($subs -join ",") + ", agent_id=" + ($agentIds -join ",") + ", principal_type=" + ($ptypes -join ",")) }
            if ($payload.PSObject.Properties["act"]) { Write-Fail "自主 token 不应包含 act" } else { Write-Pass "自主 token 不含 act" }
            $auds = @(Get-ClaimValues $payload "aud")
            if ($auds -contains $mcpResource) { Write-Pass "token aud 包含 MCP resource" } else { Write-Fail "token aud 不含 MCP resource" ("aud=" + ($auds -join ",")) }
            $issuedScopes = @((@(Get-ClaimValues $payload "scope") -join " ").Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries))
            if ($issuedScopes -contains "mcp.auth.user.read") { Write-Pass "token scope 含 mcp.auth.user.read" } else { Write-Fail "token scope 缺失" ($issuedScopes -join " ") }
            $iat = [long](@(Get-ClaimValues $payload "iat")[0]); $exp = [long](@(Get-ClaimValues $payload "exp")[0])
            if (($exp - $iat) -le 900) { Write-Pass "Agent token 寿命 ≤ 900s" ("ttl=" + ($exp - $iat)) } else { Write-Fail "Agent token 寿命超过 900s" ("ttl=" + ($exp - $iat)) }

            $session = Initialize-McpSession -McpResourceUrl $mcpUrl -AccessToken $accessToken
            if ($session.Ok) {
                Write-Pass "MCP initialize 握手成功" ("sessionId=" + $(if ($session.SessionId) { "present" } else { "none" }))
                $listTools = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "tools/list" -ParamsJson "{}" -AccessToken $accessToken -Id 2 -SessionId $session.SessionId -ProtocolVersion $session.ProtocolVersion
                $expectedTools = @("search_users", "get_user_profile", "get_user_roles", "search_roles", "get_role_detail", "get_role_users", "check_user_permission", "get_user_app_permissions", "get_user_menus")
                $foundNames = @()
                if ($listTools.Rpc -and $listTools.Rpc.result -and $listTools.Rpc.result.tools) { $foundNames = @($listTools.Rpc.result.tools | ForEach-Object { $_.name }) }
                $missingTools = @($expectedTools | Where-Object { $foundNames -notcontains $_ })
                if ($listTools.StatusCode -eq 200 -and $missingTools.Count -eq 0) { Write-Pass "tools/list 返回全部 9 个只读工具" ("count=" + $foundNames.Count) }
                else { Write-Fail "tools/list 工具清单异常" ("missing=" + ($missingTools -join ",") + ", HTTP=" + $listTools.StatusCode) }

                $toolCall = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "tools/call" -ParamsJson '{"name":"search_users","arguments":{"page":1,"pageSize":5}}' -AccessToken $accessToken -Id 3 -SessionId $session.SessionId -ProtocolVersion $session.ProtocolVersion
                if ($toolCall.StatusCode -eq 200 -and $null -ne $toolCall.Rpc -and $null -eq $toolCall.Rpc.PSObject.Properties["error"] -and $toolCall.Rpc.result.isError -ne $true) {
                    $txt = Get-RpcText $toolCall.Rpc
                    if ($txt -match "passwordHash|password_hash") { Write-Fail "search_users 返回包含密码哈希字段" $txt }
                    else { Write-Pass "search_users 工具调用成功（scope 与 RBAC 均放行）" ("preview=" + $txt.Substring(0, [Math]::Min(120, $txt.Length))) }
                } elseif ($toolCall.StatusCode -eq 403 -and $toolCall.Json -and $toolCall.Json.error -eq "access_denied") {
                    Write-Pass "RBAC 校验生效：Agent 角色不含 mcp.auth.user.read 对应权限（403 access_denied）"
                } else {
                    Write-Fail "search_users 工具调用结果异常" ("HTTP " + $toolCall.StatusCode + ", body=" + $toolCall.RawBody)
                }
            } else {
                Write-Fail "MCP initialize 失败" ("HTTP " + $session.Init.StatusCode + ", body=" + $session.Init.RawBody)
            }

            $limitedPairs = @{ grant_type = "client_credentials"; scope = "mcp.auth.user.read"; resource = $mcpResource }
            $limitedRes = Invoke-TokenRequest -Pairs $limitedPairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
            if ($limitedRes.StatusCode -eq 200 -and $limitedRes.Json -and $limitedRes.Json.access_token) {
                $limitedToken = [string]$limitedRes.Json.access_token
                $limitedSession = Initialize-McpSession -McpResourceUrl $mcpUrl -AccessToken $limitedToken
                if ($limitedSession.Ok) {
                    $stepUp = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "tools/call" -ParamsJson '{"name":"search_roles","arguments":{"page":1,"pageSize":5}}' -AccessToken $limitedToken -Id 4 -SessionId $limitedSession.SessionId -ProtocolVersion $limitedSession.ProtocolVersion
                    $stepWww = Get-HeaderValue $stepUp.Headers "WWW-Authenticate"
                    if ($stepUp.StatusCode -eq 403 -and $stepWww -match "insufficient_scope" -and $stepWww -match "mcp\.auth\.role\.read") {
                        Write-Pass "工具级 scope 缺失返回 403 insufficient_scope 且点名 mcp.auth.role.read" $stepWww
                    } else {
                        Write-Fail "工具级 scope 缺失响应不符合 RFC 6750/9728" ("HTTP " + $stepUp.StatusCode + ", WWW-Authenticate=" + $stepWww + ", body=" + $stepUp.RawBody)
                    }
                } else {
                    Write-Fail "单 scope token 初始化 /mcp 失败" ("HTTP " + $limitedSession.Init.StatusCode + ", body=" + $limitedSession.Init.RawBody)
                }
            } else {
                Write-Fail "单 scope token 申请失败（检查 Agent 是否启用、resource 是否与 PRM 一致）" ("HTTP " + $limitedRes.StatusCode + ": " + $limitedRes.RawBody)
            }

        } else {
            Write-Fail "Agent client_credentials 换票失败" ("HTTP " + $ccRes.StatusCode + ": " + $ccRes.RawBody + "（检查 Agent 启用、Client 密钥、resource 与 scope）")
        }
    }

    # ---- 4. OBO token-exchange ----
    Write-Host "`n--- 4. Agent OBO（RFC 8693 delegation） ---" -ForegroundColor Cyan
    if ([string]::IsNullOrEmpty($SourceClientId) -or [string]::IsNullOrEmpty($SourceClientSecret) -or [string]::IsNullOrEmpty($Username) -or [string]::IsNullOrEmpty($Password)) {
        Write-Skip "OBO 换票" "未提供 -SourceClientId/-SourceClientSecret/-Username/-Password"
    } elseif ([string]::IsNullOrEmpty($AgentClientId) -or [string]::IsNullOrEmpty($AgentClientSecret)) {
        Write-Skip "OBO 换票" "缺少 Agent 客户端凭据"
    } else {
        $subjPairs = @{
            grant_type = "password"
            username   = $Username
            password   = $Password
            scope      = $allScopes
            resource   = $mcpResource
        }
        $subjRes = Invoke-TokenRequest -Pairs $subjPairs -ClientId $SourceClientId -ClientSecret $SourceClientSecret
        if ($subjRes.StatusCode -ne 200 -or $null -eq $subjRes.Json -or -not $subjRes.Json.PSObject.Properties["access_token"]) {
            Write-Skip "OBO 换票" ("获取用户 subject_token 失败（来源 Client 需允许 password 且 AllowedScopes 含三类 mcp.auth.* scope）: HTTP " + $subjRes.StatusCode)
        } else {
            $subjectToken = [string]$subjRes.Json.access_token
            $subjClaims = Read-JwtPayload $subjectToken
            $subjSub = [string](@(Get-ClaimValues $subjClaims "sub")[0])
            $oboPairs = @{
                grant_type         = "urn:ietf:params:oauth:grant-type:token-exchange"
                subject_token      = $subjectToken
                subject_token_type = "urn:ietf:params:oauth:token-type:access_token"
                resource           = $mcpResource
                scope              = $allScopes
            }
            $oboRes = Invoke-TokenRequest -Pairs $oboPairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
            if ($oboRes.StatusCode -eq 200 -and $null -ne $oboRes.Json -and $oboRes.Json.PSObject.Properties["access_token"]) {
                Write-Pass "OBO 换票成功（无 Admin 回源 401）"
                $oboToken = [string]$oboRes.Json.access_token
                $oboClaims = Read-JwtPayload $oboToken
                $oboSub = @(Get-ClaimValues $oboClaims "sub")
                $oboAgentId = @(Get-ClaimValues $oboClaims "agent_id")
                $oboPt = @(Get-ClaimValues $oboClaims "principal_type")
                $oboActSub = Get-ActSub $oboClaims
                if ($oboSub -contains $subjSub -and $oboAgentId.Count -gt 0 -and $oboPt -contains "user_delegated" -and $oboActSub -eq $oboAgentId[0]) {
                    Write-Pass "OBO 主体 claim 正确：sub=用户、act.sub=agent_id、principal_type=user_delegated" ("agent_id=" + $oboAgentId[0])
                } else {
                    Write-Fail "OBO 主体 claim 不正确" ("sub=" + ($oboSub -join ",") + ", agent_id=" + ($oboAgentId -join ",") + ", principal_type=" + ($oboPt -join ",") + ", act.sub=" + $oboActSub)
                }
                if ($oboRes.Json.PSObject.Properties["refresh_token"]) { Write-Fail "OBO 不应返回 refresh_token" } else { Write-Pass "OBO 未返回 refresh_token" }
                $oboInit = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"verify-obo","version":"1"}}' -AccessToken $oboToken -Id 6
                if ($oboInit.StatusCode -eq 200) { Write-Pass "OBO token 调用 /mcp initialize 成功" } else { Write-Fail "OBO token 调用 /mcp 失败" ("HTTP " + $oboInit.StatusCode + ", body=" + $oboInit.RawBody) }
            } else {
                Write-Fail "OBO 换票失败（OBO scope 取 GrantedScopes ∩ subject_token，需 Agent 角色至少授予一个目标 MCP 权限）" ("HTTP " + $oboRes.StatusCode + ": " + $oboRes.RawBody)
            }
        }
    }

    # ---- 5. Agent 一键吊销水位线 + 停用/启用联动（可选） ----
    Write-Host "`n--- 5. Agent 一键吊销水位线与停用/启用联动 ---" -ForegroundColor Cyan
    if ([string]::IsNullOrEmpty($AdminAccessToken) -or [string]::IsNullOrEmpty($AgentId) -or [string]::IsNullOrEmpty($AgentClientId) -or [string]::IsNullOrEmpty($AgentClientSecret)) {
        Write-Skip "Agent 一键吊销水位线与停用/启用联动" "未提供 -AdminAccessToken 与 -AgentId（或 Agent 客户端凭据）"
    } else {
        $adminHeaders = @{ "Authorization" = "Bearer " + $AdminAccessToken }
        $disabled = $false
        try {
            $beforePairs = @{ grant_type = "client_credentials"; scope = $allScopes; resource = $mcpResource }
            $before = Invoke-TokenRequest -Pairs $beforePairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
            if ($before.StatusCode -ne 200 -or -not $before.Json.access_token) {
                Write-Skip "Agent 停用/启用联动" ("测试前无法换票，跳过: HTTP " + $before.StatusCode)
            } else {
                $tokenBefore = [string]$before.Json.access_token

                # 5a. 一键吊销（写 agent:revoked-at 水位线，Agent 保持启用）：旧 JWT 立即 401，新换票不受旧水位线影响
                $revokeOne = Invoke-Api -Method "POST" -Url "$($AdminBaseUrl.TrimEnd('/'))/api/agent/$AgentId/revoke" -Headers $adminHeaders
                if ($revokeOne.StatusCode -eq 200) {
                    Write-Pass "一键吊销 Agent 令牌（api/agent/{id}/revoke）返回 200"
                    $afterRevokeMcp = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"verify-revoked","version":"1"}}' -AccessToken $tokenBefore -Id 11
                    if ($afterRevokeMcp.StatusCode -eq 401) { Write-Pass "一键吊销后旧 Agent token 访问 /mcp 立即 401（revoked-at 水位线）" } else { Write-Fail "一键吊销后旧 Agent token 仍可访问 /mcp" ("HTTP " + $afterRevokeMcp.StatusCode) }
                    # 等过当前秒边界（iat 秒级 vs 水位线毫秒级），再换一张新 token 验证未被封禁
                    Start-Sleep -Milliseconds 1100
                    $reMint = Invoke-TokenRequest -Pairs $beforePairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
                    if ($reMint.StatusCode -eq 200) { Write-Pass "一键吊销后 Agent 重新换票成功（未被封禁）" } else { Write-Fail "一键吊销后 Agent 重新换票失败" ("HTTP " + $reMint.StatusCode) }
                } else {
                    Write-Fail "调用 api/agent/{id}/revoke 失败（检查 AdminAccessToken 的 api.agent.control 权限与 AgentId）" ("HTTP " + $revokeOne.StatusCode + ": " + $revokeOne.RawBody)
                }

                # 5b. 停用 / 启用联动
                $forDisable = Invoke-TokenRequest -Pairs $beforePairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
                if ($forDisable.StatusCode -eq 200 -and $null -ne $forDisable.Json -and $forDisable.Json.PSObject.Properties["access_token"]) {
                    $tokenBefore = [string]$forDisable.Json.access_token
                }
                $disableRes = Invoke-Api -Method "POST" -Url "$($AdminBaseUrl.TrimEnd('/'))/api/agent/$AgentId/disable" -Headers $adminHeaders
                if ($disableRes.StatusCode -eq 200) {
                    $disabled = $true
                    Write-Pass "Admin 停用 Agent 成功"
                    $afterDisable = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"verify-disabled","version":"1"}}' -AccessToken $tokenBefore -Id 7
                    if ($afterDisable.StatusCode -eq 401) { Write-Pass "停用后旧 Agent token 访问 /mcp 返回 401" } else { Write-Fail "停用后旧 Agent token 仍可访问 /mcp" ("HTTP " + $afterDisable.StatusCode) }
                    $newWhileDisabled = Invoke-TokenRequest -Pairs $beforePairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
                    if ($newWhileDisabled.StatusCode -ne 200) { Write-Pass "停用后无法再换票" ("HTTP " + $newWhileDisabled.StatusCode) } else { Write-Fail "停用后仍能换票" }

                    $enableRes = Invoke-Api -Method "POST" -Url "$($AdminBaseUrl.TrimEnd('/'))/api/agent/$AgentId/enable" -Headers $adminHeaders
                    if ($enableRes.StatusCode -eq 200) {
                        $disabled = $false
                        Write-Pass "Admin 启用 Agent 成功（无需手动先启用 Client）"
                        $afterEnable = Invoke-TokenRequest -Pairs $beforePairs -ClientId $AgentClientId -ClientSecret $AgentClientSecret
                        if ($afterEnable.StatusCode -eq 200 -and $afterEnable.Json.access_token) {
                            Write-Pass "启用后恢复换票成功"
                            $afterInit = Invoke-McpRpc -McpResourceUrl $mcpUrl -Method "initialize" -ParamsJson '{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"verify-enabled","version":"1"}}' -AccessToken ([string]$afterEnable.Json.access_token) -Id 8
                            if ($afterInit.StatusCode -eq 200) { Write-Pass "启用后新 token 访问 /mcp 成功" } else { Write-Fail "启用后新 token 访问 /mcp 失败" ("HTTP " + $afterInit.StatusCode) }
                        } else { Write-Fail "启用后恢复换票失败" ("HTTP " + $afterEnable.StatusCode + ": " + $afterEnable.RawBody) }
                    } else {
                        Write-Fail "Admin 启用 Agent 失败" ("HTTP " + $enableRes.StatusCode + ": " + $enableRes.RawBody)
                    }
                } else {
                    Write-Fail "Admin 停用 Agent 失败" ("HTTP " + $disableRes.StatusCode + ": " + $disableRes.RawBody + "（检查 AdminAccessToken 权限 / AgentId）")
                }
            }
        } finally {
            if ($disabled) {
                $null = Invoke-Api -Method "POST" -Url "$($AdminBaseUrl.TrimEnd('/'))/api/agent/$AgentId/enable" -Headers $adminHeaders
            }
        }
    }
}
catch {
    Write-Fail "脚本执行异常" $_.Exception.Message
}

Write-Host ""
Write-Host ("验证结束：通过 {0}，失败 {1}，跳过 {2}" -f $script:Passed, $script:Failed, $script:Skipped) -ForegroundColor Cyan
if ($script:Failed -gt 0) { exit 1 }
exit 0
