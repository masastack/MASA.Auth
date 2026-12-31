# MCP 互操作门禁（官方 TypeScript SDK）

用官方 `@modelcontextprotocol/sdk` 的 `Client` + `StreamableHTTPClientTransport` 对真实运行的 Admin `/mcp` 做端到端互操作验证（设计文档 §12 B 门禁）：

1. 无 token 调 `/mcp` → 401 且 `WWW-Authenticate` 含 `resource_metadata`
2. 拉 PRM（RFC 9728）与 AS 元数据（RFC 8414）：`resource`、`authorization_servers`、三类 `mcp.auth.*` scope、PKCE `S256`、CIMD / RFC 9207 声明
3. 获取令牌两种模式：
   - **完整 PKCE 授权**（默认）：预注册 `Native`/公共 loopback 客户端 + 登录 SSO + Consent（脚本打印授权 URL 并尝试打开默认浏览器；loopback 回调接收 code 后带 `resource` 换票）
   - **已存 token 冒烟**：设置 `MCP_INTEROP_TOKEN` 跳过浏览器流程
4. 官方 SDK `listTools`（9 个只读工具）与 `callTool`（默认 `search_users`）

## 运行前提

- 已启动真实 SSO + Admin（本地自签 HTTPS 可用 `NODE_TLS_REJECT_UNAUTHORIZED=0`）
- 在 Auth 管理端准备一个预注册 `Native` 公共客户端（`RequirePkce=true`、`RequireClientSecret=false`、`AllowedGrantTypes=[authorization_code]`、`RedirectUris` 含 `http://127.0.0.1:18923/callback`、`AllowedScopes` 含 `mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read`）
- 测试用户需要被授予目标工具对应的 RBAC 权限（经「MCP」菜单 Element 或角色授权），否则 `tools/call` 会被 Admin `/mcp` 的 RBAC 层以 HTTP 403 `access_denied` 拒绝
- 需要 Node.js 18+ 且能访问 npm（安装 `@modelcontextprotocol/sdk`）

## 命令

```bash
cd tests/interop-mcp
npm install
# 完整 PKCE 授权（交互式浏览器）
MCP_INTEROP_CLIENT_ID=<client_id> node verify-interop.mjs
# 或者已存 token 快速冒烟
MCP_INTEROP_TOKEN=<access_token> node verify-interop.mjs
```

可选环境变量见 `verify-interop.mjs` 顶部注释。CIMD 客户端互操作需要公网 HTTPS 托管元数据文档（SSRF 规则拒绝内网地址），本地/CI 以 `tests/Masa.Auth.Web.Sso.Tests/CimDProtocolTests.cs` 覆盖协议细节。
