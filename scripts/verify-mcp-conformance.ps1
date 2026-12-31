#requires -Version 5.1
<#
.SYNOPSIS
    对已启动的 MCP Server（当前为 Admin `/mcp`）运行官方 @modelcontextprotocol/conformance 的 server 一级套件。

.DESCRIPTION
    设计文档第 12 章已核实：conformance 的 server 子命令只支持 active / all / draft / pending，不存在 auth 套件；
    `--suite auth` 是 client 子命令的套件，不能用于验收授权服务器或 MCP Server。
    本脚本封装 `npx @modelcontextprotocol/conformance server --url <McpUrl> --suite active --spec-version 2026-07-28`。
    运行前请按 conformance README 准备授权测试上下文（如 MCP_CONFORMANCE_CONTEXT / 测试凭据），脚本不内置任何生产凭据。

.EXAMPLE
    pwsh -File scripts/verify-mcp-conformance.ps1 -McpUrl "https://localhost:18102/mcp"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$McpUrl,
    [string]$Suite = "active",
    [string]$SpecVersion = "2026-07-28",
    [switch]$DryRun
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = "Stop"

if ($Suite -notin @("active", "all", "draft", "pending")) {
    throw "conformance server 的 --suite 只支持 active / all / draft / pending（不存在 auth 套件）：$Suite"
}

$npxArgs = @("-y", "@modelcontextprotocol/conformance", "server", "--url", $McpUrl, "--suite", $Suite, "--spec-version", $SpecVersion)
Write-Host ("npx " + ($npxArgs -join " "))
if ($DryRun) { exit 0 }

$npx = Get-Command npx -ErrorAction SilentlyContinue
if ($null -eq $npx) {
    Write-Host "未找到 npx：请先安装 Node.js 并在网络可达 npm 的环境执行本脚本。" -ForegroundColor Red
    exit 2
}

& npx @npxArgs
exit $LASTEXITCODE
