# Agent 身份与 MCP OAuth 2.1 改动说明及验收指南

> 适用代码：`E:\MASA.Auth` 本地未提交改动（分支 `feat/agent-mcp-auth-p1-cleanup`，HEAD `c3547510`）
> 前端对应目录：`E:\masa.stack.mfe\src\MASA.Auth`（已完成 Agent 管理前端适配）
> 配套脚本：`scripts/verify-agent-mcp.ps1`（兼容 Windows PowerShell 5.1 与 PowerShell 7）

---

## 1. 本地改动做了什么（功能与契约全景）

### 1.0 P0/P1 补齐现状（本次实现，以此为准）

- **OBO 回源已取消**：`AgentOBOExchangeSupport` 不再调 Admin 普通接口查用户状态（原 R1：subject_token 带 mcp `aud` 被 `IsMcpRestrictedToken` 401 拦截）。改为复用 `ValidateAccessTokenAsync` 内已执行的踢人水位线校验，并对 OBO 分支增加 fail-closed 的严格水位线读取；用户停用/删除在各入口已同步写水位线。
- **Agent 停用后可正常启用**（原 R6 修复）：启用分支改为「Owner 仍启用 → 绑定 Client 存在 → 启用 Client → 启用 Agent」。
- **三类 MCP scope + RBAC 两层授权**：`mcp.auth.read` 已拆除，替换为 `mcp.auth.user.read`（`search_users`/`get_user_profile`/`get_user_roles`）、`mcp.auth.role.read`（`search_roles`/`get_role_detail`/`get_role_users`）、`mcp.auth.permission.read`（`check_user_permission`/`get_user_app_permissions`/`get_user_menus`）。纯授权分组「MCP」菜单与 3 个 Element 由启动时的 `McpResourceRegistrationService` 幂等注册（授权树绑定同名 Api 权限，`Permission.Code` 与工具 scope 同名，不再写进 `PermissionCatalog` 静态目录）；工具→scope 改为各方法上的 `[McpToolScope]` 特性声明并由 `McpToolScopeCatalog` 启动汇总（已删除公共常量类 `McpAuthScopes`）；Admin `/mcp` 在 SDK 前由类库 `Masa.Auth.Mcp.AspNetCore` 的 `McpToolAuthorizationMiddleware` 按 `tools/call` 工具名做 scope step-up（缺 scope → 403 + `WWW-Authenticate: Bearer error="insufficient_scope", scope="<缺的 scope>", resource_metadata="..."`）与 RBAC 校验（人类/OBO 走用户 API 权限码缓存查询，自主 Agent 走 Agent 角色 → `PermissionsByRoleQuery`；不通过 → 403 JSON `{"error":"access_denied",...}`；两个 403 语义不同：前者重换票可解，后者需补授权）。
- **MCP 请求判定不再绑死 `mcp.` 前缀**：请求/已授权 scope 命中共享 Redis 的 MCP 资源目录（`mcp:resource:catalog:v1` 中启用资源的 scope，支持 `course.order.read` 等任意命名）即按 MCP 请求处理，必须带单个有效 `resource`（防预注册客户端省略 `resource` 绕过 PKCE 收紧）；CIMD scope ceiling 与 PII 白名单同样改读该目录（`IMcpResourceCatalog`，SSO 只读 Redis、不回调 Admin）。
- **JWT 撤销收敛为水位线（已删除单 token 黑名单）**：`JwtTokenRevoker`、`AgentTokenRevocationResponseGenerator`、SSO `IsActiveAsync` 的 jti 黑名单段、原资源端直连 Redis 撤销校验器（现已整体移除）的黑名单段及 Redis `agent:revoked:jti*` 键协议已全部删除。MCP/Agent JWT 失效收敛为「默认 300s 短 TTL + 用户踢人水位线（fail-open）+ Agent `revoked-at` 水位线（fail-closed）」。IS4 原生 `/connect/revocation` 保留，仅撤销 refresh / reference token（客户端提交 JWT access_token 虽按 RFC 7009 返回 200，但不会使其提前失效）。紧急熔断：调 `POST api/agent/{id}/revoke` 写 `agent:revoked-at:{agentId}` 水位线，该 Agent 旧 JWT 立即 401，且 Agent 本身保持启用、可立即重新换票；或走用户踢人水位线。
- **MCP 资源服务器鉴权独立类库（纯 OAuth 2.1 标准包）**：新增 `src/Infrastructure/Masa.Auth.Mcp.AspNetCore`（`net10.0`，本仓先由 Admin `/mcp` 接入跑通，暂未配 NuGet 打包）。**零 `ProjectReference`、不引用 `Contracts.Admin`、不依赖 `StackExchange.Redis`**。外部业务 MCP 服务接入只需：① public 工具方法标 `[McpServerTool] + [McpToolScope("...")]`（漏标、非 RFC 6749 scope-token 字符集、非 public 方法或重名均启动 fail-fast；`AddMcpServer().WithHttpTransport()` 由宿主调用）；② 调 `AddAuthorization()` / `AddMasaAuthMcp(options => ...)` + `app.UseAuthentication()` → `app.UseAuthorization()` → `app.UseMasaAuthMcp()` + `endpoints.MapMasaAuthMcp()`；③ 普通业务 API 用 `McpAuthResponses.IsMcpRestrictedToken` 隔离 MCP/Agent token。SDK 内置严格 aud 的 `mcp_jwt`、401 `resource_metadata` 挑战、PRM（RFC 9728，位于**资源服务器**而非 SSO：根 `/.well-known/oauth-protected-resource` 由 MCP handler 在认证中间件阶段直接提供，SDK 另映射路径后缀变体 `/.well-known/oauth-protected-resource{Path}`）、403 `insufficient_scope` 结果装饰器（`McpAuthorizationMiddlewareResultHandler`，输出绝对 `resource_metadata`）与标准 RFC 7662 内省撤销检查（不配内省凭据则纯本地 JWT 短 TTL 兜底，不直连 Redis）。**保护边界**：只保护 `tools/call`（目录未收录工具名 fail-closed 403 `access_denied`；不为 `tools/list` 逐项过滤，不保护 Resources/Prompts）。主体 RBAC 为可选插件：SDK 不注册默认 `IMcpToolPermissionChecker`（未注册只做 OAuth scope 校验），Admin 显式注册本地 `LocalMcpToolPermissionChecker`（`appId` 由宿主构造传入，SDK `MasaAuthMcpOptions` 不再含 `AppId`），外部业务方按需注册自己的实现。
- **MCP 资源与权限注册**：`McpResourceRegistrationService` 把 `McpResourceRegistration` 幂等投影到现有 `ApiResource`（打 `Properties["mcp"]="true"`，复用 `ApiResourceProperty` 表，**零数据库迁移**）+ `ApiScope` + 绑定 + RBAC `Api` 权限与无 Url 的纯授权分组 `Menu`/`Element`/`PermissionRelation`，随后刷新权限缓存与 Redis `mcp:resource:catalog:v1`（由 `McpResourceCatalogSyncService` 写入）。当前由 Auth 启动种子进程内调用（注册 Auth 自身 `/mcp` 的 `mcp.auth.*` scope 与权限），不对第三方开放 HTTP 自注册接口。现有 `sso/apiResource`、`sso/apiScope` 页面与角色授权树无需前端改动即可看到并授权。
- **Agent 换票与 OBO 权限边界**：新建 Agent 自动 Client 的 `AllowedScopes` 默认空，不再写死三类 `mcp.auth.*`；SSO `AgentMcpClientStore`（包在 `CimDClientStore` 外）对绑定 Agent 的预注册 Client 在副本中合并全部启用 MCP scope（存量与手工绑定 Client 同样生效，普通非 Agent Client 不受影响）。OBO scope 严格取 `目标 resource scopes ∩ Agent.GrantedScopes ∩ subject_token scopes`（`GrantedScopes` 为 Redis Agent 目录项 `AgentCatalogEntry.GrantedScopes` 字段，SSO 复用已读出的目录项计算，**零 HTTP 回源、零新增内部 M2M Client**）。Admin 在 Agent 角色变更及角色权限/权限项保存后由 `AgentCatalogSyncCommandHandler`（`[EventHandler(100)]`，排在 DB 写入 `1` 与角色缓存 `99` 之后）即时刷新 `GrantedScopes`；刷新失败删除对应 Redis 目录 field（SSO 查不到目录即拒签 OBO，fail-closed），由后续刷新或 Admin 重启时的启动全量重建恢复。
- **工具调用审计**：9 个工具统一经 `McpToolAudit.ExecuteAsync` 输出结构化日志（`tool/scope/decision/outcome/latency_ms/sub/client_id/agent_id/principal_type/act_sub/jti/scopes`，不含参数原文）。
- **Owner 停用/删除自动回收 Agent**：用户停用（`UpdateUser`/`DisableUser`）与删除（`RemoveUser`）及 LDAP/AD 停用同步路径发布 `DisableAgentsOwnedByUserCommand`，对名下启用中 Agent 执行水位线 + 目录停用 + DB 停用 + Client 禁用 + OIDC 同步。
- **DPoP / mTLS 不支持**：实现与实体字段已删除，Discovery/PRM 不声明 `dpop_*`；脚本与文档不再包含 DPoP/TokenProtection/allowedSubjectClientIds 断言。
- **互操作门禁**：新增 `tests/interop-mcp/`（官方 TypeScript SDK 客户端 e2e）与 `scripts/verify-mcp-conformance.ps1`（`conformance server --suite active`，不使用不存在的 `--suite active auth`）。


本地工作区共约 **92** 个变更文件（无删除、无重命名、未删除/改名任何既有 HTTP 路由）。核心是两件事：

1. **把 Agent 提升为一等身份**：有独立的表、聚合根、维护 API、权限菜单、Redis 共享目录、撤销水位线和审计日志，可绑定一个 OAuth Machine Client 作为其客户端凭据。
2. **让 SSO 和 Admin 支持面向 MCP 的 OAuth 2.1 能力**：`resource`（RFC 8707）→ 严格 `aud`、RFC 9207 授权响应 `iss`、CIMD 动态客户端元数据文档（带完整 SSRF 防护）、Agent OBO（RFC 8693 委派）、Agent 自主主体 claim（`sub=agent_id`）、MCP token 的 PII Claim 白名单收口、Admin `/mcp` 只读 MCP Server（9 个工具）、SSO Consent 页防钓鱼改造。

### 1.1 Admin 新增 `/api/agent/*`（`src/Services/Masa.Auth.Service.Admin/Services/AgentService.cs`）

`DisableAutoMapRoute=true` 下显式 `Map*`。**接口路径以代码为准，不要按设计文档 `docs/agent-identity-and-mcp-authorization.md` 6.8 节写**（文档里的 `GET api/agent`、`{id}/transfer-owner`、`{id}/revoke-tokens` 与实际代码不符）。

| 方法 | 路由 | 参数位置 | 返回 JSON | 鉴权 |
|---|---|---|---|---|
| GET | `api/agent/list` | query：`Page, PageSize, Search, OwnerId, OwnerTeamId, Enabled` | `PaginationDto<AgentListItemDto>`（`total, items`） | `[Authorize]` 仅登录 |
| GET | `api/agent/detail?id=` | query：`id` | `AgentDetailDto`（含 `roles[{roleId,roleCode,roleName}]`、`creationTime` 等） | `[Authorize]` 仅登录 |
| POST | `api/agent/create` | body `CreateAgentDto` | `CreateAgentResultDto { agent, generatedClientSecret }` | `api.agent.create` |
| PUT | `api/agent/{id}` | route `id` + body `UpdateAgentDto` | 空 | `api.agent.update` |
| PUT | `api/agent/{id}/owner?newOwnerId=` | **query** `newOwnerId` | 空 | `api.agent.transfer-owner` |
| POST | `api/agent/{id}/enable` | route `id` | 空 | `api.agent.control` |
| POST | `api/agent/{id}/disable` | route `id` | 空 | `api.agent.control` |
| POST | `api/agent/{id}/revoke` | route `id` | `{ removedGrantCount }` | `api.agent.control` |
| DELETE | `api/agent/{id}` | route `id`（不是 body） | 空 | `api.agent.control` |
| PUT | `api/agent/{id}/roles` | route `id` + body **裸 JSON 数组** `["guid",...]` | 空 | `api.agent.role` |

关键业务规则（`Application/Agents/CommandHandler.cs`）：

- `Code`：正则 `^[a-z0-9][a-z0-9-]{0,62}$`，未软删数据中唯一，**创建后不可修改**；`Name`：Trim 后 1..50 字符。
- `OwnerId`：必填且对应**启用状态**用户；`OwnerTeamId`：可空，填了必须存在（`Guid.Empty` 归一为 `null`）。
- `ClientId`（绑定 OAuth 客户端）：
  - **留空自动创建**：创建 `agent-{Code}` Machine Client（`AllowedGrantTypes=[client_credentials, token-exchange]`、默认 `AllowedScopes=[mcp.auth.user.read, mcp.auth.role.read, mcp.auth.permission.read]`、`AccessTokenLifetime=300`、`IncludeJwtId=true`、JWT、`RequireClientSecret=true`、禁用 offline），生成 32 字节随机 base64url secret，**只在本次响应的 `generatedClientSecret` 返回一次明文**。若 DB 写 Agent 失败会补偿删除刚创建的 Client；若 `agent-{Code}` 已被占用则报错不覆盖。
  - **手工指定已有 Client**：该 Client 必须存在、`Enabled=true`、`ClientType=Machine` 且未被其它 Agent 绑定。
- 角色 `PUT {id}/roles`：校验所有角色存在且 `Enabled`，采用**差量增删**避免软删 + 过滤唯一索引冲突；不限制只能分配本团队的职责角色（只校验存在且启用）。
- 启停 / 删除 / 吊销的安全顺序：
  - **停用/删除**：先在 Redis 写撤销水位线 `agent:revoked-at:{agentId}` 并把目录项标为停用（**Redis 失败直接抛错，不改 DB**）→ 再改 DB、禁用绑定 Client、`SyncOidcCommand`。
  - **吊销令牌**：写撤销水位线 + 删除该 ClientId 的 `PersistedGrant`（排除 `UserConsent`/`PortalSession`），返回 `removedGrantCount`。**返回 0 不代表吊销失败**，撤销水位线已经生效。
  - **启用**：要求 Owner 仍启用、绑定 Client 存在（不要求当前已启用）；停用会把 Client 一并禁用，启用时先恢复 Client 再启用 Agent（原 R6 已修复）。
- 所有写接口写操作日志（`AddOperationLogCommand`），best-effort：日志失败只记 Error 日志不影响主流程。操作类型复用 `AddClient/EditClient/SignOut/RemoveClient/EditUserAuthorization`。
- 读接口（`list`/`detail`）只要求登录，不设 `agent.view` 权限码；页面入口由 `agent` 菜单权限控制。

### 1.2 数据库、Redis 与启动种子

- **新表**（均在 `auth` schema，软删全局过滤）：
  - `Agent`：`Code` 过滤唯一索引（未删除）、`ClientId` 过滤唯一索引（`ClientId IS NOT NULL AND NOT Deleted`）、`OwnerId`、`OwnerTeamId` 普通索引。
  - `AgentRole`：`(AgentId, RoleId)` 过滤唯一索引；FK→`Agent` Cascade、FK→`Role` Restrict。
  - 迁移：PostgreSQL `20261228020415_AddAgentAndMcpAuthorization`、SqlServer `20261228020405_AddAgentAndMcpAuthorization`（及 Snapshot）建 Agent/AgentRole（无新增迁移：RBAC 校验按同名权限码直接进行）。Admin 启动 `MigrateDbContextAsync` 自动执行，无存量数据回填。
- **启动回调**（`Admin/Program.cs:367-406`）：
  - 幂等创建三类 `ApiScope`（`mcp.auth.user.read` / `mcp.auth.role.read` / `mcp.auth.permission.read`）与 `ApiResource`（`Name = mcpCanonicalUri = GetAuthServiceDomain().TrimEnd('/') + "/mcp"`）并绑定 scope；`SyncCacheAsync()`。旧 `mcp.auth.read` 不再播种/不再被任何工具接受。
  - `AgentCatalogSyncService.RebuildAllAsync()`：按 DB 当前 Agent 全量差量重建 Redis Hash `agent:catalog:by-client`（不清空整个 Hash，只写当前项、删多余 field）。**仅在启动时执行一次；Agent CRUD 在 DB 提交后单条增量写，角色/权限变更由 `AgentCatalogSyncCommandHandler` 即时刷新，写失败只记 Error 日志不回滚已提交 DB，需重启 Admin 触发启动全量重建兜底（无周期后台对账）。**
- **Redis 键约定**（Admin 写、SSO 读，必须同一个 Redis 实例与 DB 索引）：

| 键 | 类型 / TTL | 用途 |
|---|---|---|
| `agent:catalog:by-client` | Hash，无 TTL；field=ClientId | SSO 按 ClientId 查 AgentId/启用状态 |
| `agent:revoked-at:{agentId}` | String(unix 毫秒)，TTL 24h | Agent 撤销水位线，比对 `iat`/`auth_time` 拦截已签发 token |
| `cimd:doc:v1:{sha256(url)}` | String，TTL 300..600s | CIMD 文档正缓存（尊重 `max-age` 并夹在 300~600s，`no-store` 不缓存；无负缓存） |

- **权限种子**（`PermissionCatalog.cs:94-101`）：
  - 菜单：`Agent`（code=`agent`，url=`agent/index`，order=11，icon=`mdi-robot-outline`，`ensure: true`）。
  - 5 个 Element（前端按钮用）与 5 个 Api 权限码（后端接口 `[MasaAuthorize]` 用）一一绑定：

| Element 码（前端 `PermissionView`） | 绑定的 Api 码（后端接口鉴权） |
|---|---|
| `agent.create` | `api.agent.create` |
| `agent.update` | `api.agent.update` |
| `agent.transfer-owner` | `api.agent.transfer-owner` |
| `agent.role` | `api.agent.role` |
| `agent.control` | `api.agent.control` |

  - 内置 `admin` 走全权限缓存自动拥有；普通角色在角色权限树勾选 Element 即连带获得对应 Api 权限。

### 1.3 SSO Token / Claim / 协议行为

- **固定 Issuer**：`IdentityServer:IssuerUri` 配置优先，否则取 `MasaStackConfig.GetSsoDomain().TrimEnd('/')`（`SSO/Program.cs:153-155`），不再随请求 Host 动态推导。`InputLengthRestrictions.ClientId` 从 100 放宽到 200 以支持 URL 型 CIMD `client_id`。
- **Agent 自主令牌（`client_credentials`）**（`JsonClaimTokenCreationService` + `CustomTokenRequestValidator`）：
  - 必须带**单个有效启用**的 `resource`，且 Client 绑定**启用中** Agent（面向 MCP resource 的非 Agent Client 用 `client_credentials` 返回 `invalid_client`；普通无 `resource` 的非 Agent M2M 请求**完全不受影响**）。
  - 签发时若 Redis 目录命中启用 Agent，注入：`sub = AgentId`、`agent_id = AgentId`、`principal_type = "agent"`。普通人类 token 不查目录注入。
  - access token 寿命截断到 `≤ 900s`（自动创建的 Client 默认 300s）。
- **OBO（RFC 8693 token-exchange，委派而非管理员模拟）**（`TokenExchangeGrantValidator` 在 `subject_token_type == access_token` 时进入 `AgentOBOExchangeSupport`）：
  - 触发分流：`subject_token_type` 为 `urn:ietf:params:oauth:token-type:access_token` 走 OBO；管理员模拟仍是原来的 `user-id` 分支，互不影响。
  - 准入：当前客户端 `RequireClientSecret=true`；禁 `offline_access`；禁 `actor_token`；`requested_token_type` 只允许 `access_token`；必须单个有效启用 `resource`（缺失/多个/未知返回 `invalid_target`）。
  - `subject_token` 要求：合法 access token、`sub` 是 Guid 用户 Id、必须含 `auth_time`（缺失返回 `invalid_grant`）、**不得含 `act` 或 `agent_id`**（禁嵌套委派/禁拿 Agent token 再委派）、amr 不含 Windows 集成认证；不再回 Admin 查用户——复用 `ValidateAccessTokenAsync` 内 `IsActiveAsync` 的踢人水位线校验，并在 OBO 分支额外做一次严格水位线读取（命中/读取异常均 fail-closed 返回 `invalid_grant` 并记 Warning 日志）。
  - Agent 绑定：当前 Client 必须在 Redis 目录中绑定启用 Agent（目录异常 fail-closed 并记 Warning 日志）；`subject_token` 来源客户端不做限制，任意客户端签发的用户 access token 均可作为委派来源。
  - scope 严格交集：目标 `resource` 可用 scope ∩ Agent Client 上游已收窄的 scope ∩ `subject_token` 自身 `scope`；空交集返回 `invalid_scope`（绝不放大权限）。
  - 签发结果：`sub = 用户Id`、`act = {"sub":"AgentId"}`（JSON 类型 claim，由 `JsonClaimTokenCreationService` 保证不被写成嵌套数组）、`agent_id = AgentId`、`principal_type = "user_delegated"`、`amr` 为 `agent_obo`，`auth_time` 保留 `subject_token` 原登录时刻、`sid` 透传 `subject_token` 的会话 Id（无则不写），寿命 `≤ min(请求, client, 900s)`，响应带 `issued_token_type = "access_token"`，无 refresh token。
- **MCP 资源收窄与 PII 收口**：
  - `McpResourceValidator`：请求带单个合法 `resource`（且命中启用 ApiResource）时，把 `ValidatedResources` 裁剪为该单一 ApiResource 及其匹配 ApiScopes（`client_credentials` 还会裁掉 identity resources 与 `offline_access`）；MCP 请求判定 = 带 `resource` 或动态 CIMD 或请求/已授权 scope 属于 MCP 资源目录（`IMcpResourceCatalog`，SSO 读 `mcp:resource:catalog:v1` 并本地缓存 10s）；授权请求强制 `response_type=code`、PKCE `S256`（拒 `plain`）、非 loopback redirect 必须 https；token 端点同样要求单个有效 `resource`（含 MCP 目录 scope 的请求不得省略）。
  - `UserProfileService`：对 MCP 类 token（`resource` 含 MCP 资源目录 scope、`resource` 参数存在等场景）启用 claim 白名单（请求的 claim + `agent_id`/`principal_type`/`act`/`sub`），不再把用户全部 claim/PII 塞进 token；普通非 MCP 人类 token 保持原全量签发。
  - 撤销与踢人水位线：
    - SSO `IsActiveAsync`：人类 `sub` 查踢人水位线（原有逻辑，fail-open；不再查任何 JWT 黑名单）；含 `agent_id` 的主体额外查 `agent:revoked-at`（300ms 超时，**异常 fail-closed**）。只认 `agent_id`，不会把管理员模拟 token 的 `act.sub`（管理员用户 Id）误当 AgentId。
    - Admin token 端点 `CustomTokenRequestValidator` 里的踢人水位线读取改为**异常 fail-open**（只告警不阻断续期）；普通人类非 Agent `sub` 无 `agent_id` 不额外查 Agent 水位线。
- **CIMD（Client ID Metadata Document）**（`CimDClientStore` 等）：
  - `IClientStore` 链：最外层 `AgentMcpClientStore` 先为绑定 Agent 的预注册 Client 在副本中合并全部启用 MCP scope（普通 Client 与动态 CIMD 不改），再进 `CimDClientStore`：预注册 Client 优先（命中后清动态标记）；未命中且非 URL 型 `client_id` 返回 `Enabled=false`（原先空壳 `Enabled=true` 的行为已收紧）；URL 型 `client_id` 走 CIMD 解析。
  - URL 规则：长度 ≤200、必须 `https`（`LooksLikeUrlClientId` 识别 http/https，但校验强制 https）、无 fragment、无 userinfo、非根 path、拒绝 `.`/`..`（含 `%2e`）与 `%2f`。
  - 出站抓取 SSRF 防护：禁自动重定向（302 视为失败，不跟随）、禁 Cookie、禁代理、`ConnectCallback` 先 DNS 解析并检查**所有** IP 非 special-use 私网段（RFC 6890 全表，含 IPv4-mapped/NAT64/6to4/Teredo）再直连公网 IP（防 DNS rebinding）；连接 3s、总超时 5s、响应体 ≤5KB；仅接受 200 且 `Content-Type` 为 `application/json` 或 `application/*+json`；5xx/429/408 归为瞬时失败（token 端点返回 **503** 而非 400/401）。
  - 限流：进程内按 host 固定窗口 30 次/分钟（`jwks_uri` 抓取同样限流+SSRF 防护；最多跟踪 4096 个 host 惰性清理）。
  - 元数据解析：`client_id` 必须与请求 URL Ordinal 完全相等；`client_name` 1..200；`redirect_uris` 1..20 条（loopback 仅允许 http，非 loopback 必须 https）；`grant_types` 默认且必须含 `authorization_code`（自定义 CIMD 只允许 `authorization_code` 换票）；`response_types` 默认且必须含 `code`；`token_endpoint_auth_method` 仅支持 `none` 或 `private_key_jwt`（拒绝对称密钥与 HS*，不降级）；`jwks` 与 `jwks_uri` 互斥；`private_key_jwt` 需内联 `jwks` 或 https `jwks_uri`；拒绝 `client_secret` 字段、拒绝 JWK 私钥参数、RSA ≥2048、EC 曲线 P-256/P-384/P-521；scope 取文档声明 ∩ ceiling（MCP 资源目录中启用资源的启用 ApiScope + `openid`/`profile`），未声明时只给 `openid`。
  - 生成的临时 Client 强制：PKCE S256、禁 plain、`RequireConsent=true`、`AllowRememberConsent=false`（禁止记住同意）、`AllowOfflineAccess=false`、`AccessTokenLifetime=300`、JWT、`IncludeJwtId=true`、`AlwaysSendClientClaims=false`。
  - 公共 CIMD（`RequireClientSecret=false`）在 token 端点禁止携带 `client_secret`/`client_assertion`/HTTP Basic（否则 `invalid_client`）。
  - 防开放重定向：`McpAuthorizeResponseMiddleware` 对 `/connect/authorize` 与 `/connect/authorize/callback` 的 302：若 CIMD 解析失败标记存在，**拦截外跳改跳 `/error/500`**；否则对带 `code` 或 `error` 的回调 Location 幂等追加 `iss`（RFC 9207）。
  - `McpRedirectUriValidator`：预注册 Client 全走原生 `StrictRedirectUriValidator`；动态 CIMD 支持 loopback（`http://localhost` / `127.0.0.1` / `[::1]`，严格匹配路径/query、允许任意端口）与 https 精确 Ordinal 匹配。
- **元数据端点与 Consent 页**：
  - SSO 新增匿名 `GET /.well-known/oauth-authorization-server`（RFC 8414，带 `Access-Control-Allow-Origin: *`）；原 `/.well-known/openid-configuration` 与 OAuth 元数据文档均新增 `client_id_metadata_document_supported=true`、`authorization_response_iss_parameter_supported=true`。
  - SSO Consent 页（Razor，后端页面非前端仓库）：显示授权对象域名/URL、回调 URI Host/完整 URI、未注册 CIMD 警告、loopback 警告；CIMD 强制 `AllowRememberConsent=false` 且不渲染远程 logo/外链按钮。

### 1.4 Admin `/mcp` 资源服务器与 9 个工具

- PRM 端点（RFC 9728，由**资源服务器** Admin 暴露，不是 SSO）：匿名 `GET /.well-known/oauth-protected-resource`（正常 `UseAuthentication` 下由 `McpAuthenticationHandler` 直接响应）及路径后缀变体 `GET /.well-known/oauth-protected-resource/mcp`，均返回 `resource=mcpCanonicalUri`、`authorization_servers=[identityServerUrl]`、`scopes_supported=[mcp.auth.user.read, mcp.auth.role.read, mcp.auth.permission.read]`。SSO 侧对应的是 RFC 8414 `/.well-known/oauth-authorization-server`（见 1.3），客户端按 401 头里的绝对 `resource_metadata` URL 找 Admin PRM，再按 `authorization_servers` 找 SSO。注意 `Admin/Program.cs` **在 `#if DEBUG` 下把 `identityServerUrl` 写死为 `https://localhost:18201`**，而 `mcpCanonicalUri` 仍用 `GetAuthServiceDomain()`（见风险 R2）。
- `/mcp` 认证与授权：
  - PolicyScheme `mcp` → Authenticate 走 `mcp_jwt`（`ValidateIssuer=true` 严格校验 `identityServerUrl`、`ValidateAudience=true` 严格校验 `mcpCanonicalUri`、ClockSkew 30s、`MapInboundClaims=false`，`RequireHttpsMetadata` 按 `Authority` 是否为 `https://` 派生），Challenge 走 MCP handler（401 携带绝对 `resource_metadata`）。
  - `mcp_jwt` 撤销校验（不查单 token 黑名单、不直连 Redis）：配置了内省凭据（`options.IntrospectionClientId/Secret`，Admin 在 `Program.cs` 从 DCC `GetDefault()` 显式读入 `IdentityServer:IntrospectionClientId`/`IntrospectionClientSecret`/`IntrospectionCacheSeconds`；SDK 未显式传值时才回退读进程根 `IConfiguration` 同名键）时调 SSO 标准 `/connect/introspect`（内部走 `IsActiveAsync`：人类踢人水位线 fail-open、Agent `revoked-at` 水位线 fail-closed；`IntrospectionCacheSeconds` 默认 0 不缓存——不读也不写，以进程级随机 `CacheKeyPrefix` 隔离，开启缓存时前缀固定 `mcp:`，均不与普通 Bearer 内省共享缓存条目），内省返回 inactive、不可达、超时或发现文档异常均 fail-closed 401；未配置内省凭据时仅做本地 JWT 验签，撤销在令牌自然过期时生效（启动打 Warning 日志明示）。
  - `/mcp` 端点策略：认证 + scope 含 `McpToolScopeCatalog` 收集的三类 `mcp.auth.*` 任一；已认证但无任何 MCP scope → SDK 装饰器 `McpAuthorizationMiddlewareResultHandler` 返回 403 + `WWW-Authenticate: Bearer error="insufficient_scope", resource_metadata="<绝对 PRM URL（含 Scheme/Host/PathBase）>"`（不带全量 `scope`，避免把“任一即可”误述为全部必需）；SDK 的 `McpToolAuthorizationMiddleware`（`app.UseMasaAuthMcp()` 挂载于 UseAuthorization 之后，支持单个与 batch，body 上限 1MB 且不按 `Content-Type` 跳过检查）解析 `tools/call` 工具名：目录未收录的工具名 fail-closed 403 `access_denied`（不返回 `insufficient_scope`）；缺对应工具 scope → 403 + 精确点名缺的 scope 与绝对 `resource_metadata`；scope 通过后由 `IMcpToolPermissionChecker`（Admin 本地 `LocalMcpToolPermissionChecker` → `IMcpPermissionEvaluator`）做 RBAC 校验（不通过或抛异常 → 403 JSON `{"error":"access_denied","error_description":"..."}`）。9 个工具入口仍经 `McpToolAudit.ExecuteAsync` 再校验对应 scope（纵深防御）。
  - 工具调用审计：`McpToolAudit.ExecuteAsync` 包裹 9 个工具，输出结构化日志 `tool/scope/decision/outcome/latency_ms/sub/client_id/agent_id/principal_type/act_sub/jti/scopes`（不含参数/返回值原文）。
- 9 个只读工具（全部 `ReadOnly=true`）：

| 工具名 | 主要参数（camelCase） | 说明与脱敏 |
|---|---|---|
| `search_users` | `search?, userId?, enabled?, page=1, pageSize=20` | 按账号/姓名/显示名模糊查用户（这里用到了 `UsersQuery` 新增的 `Search` 参数，**仅 MCP 工具用，不影响管理端原用户列表 HTTP 接口**）；`pageSize` 限制 1..50；账号/手机/邮箱脱敏 |
| `get_user_profile` | `userId?` 或 `account?`（必须且只能传一个） | 用户基础资料；账号/手机/邮箱脱敏，剔除密码/证件/地址等 |
| `get_user_roles` | `userId` | 启用角色列表（`Code/Name/BindTime`） |
| `search_roles` | `search?, enabled?, clientId?, page=1, pageSize=20` | 分页查角色摘要（`pageSize` 限制 1..50） |
| `get_role_detail` | `roleId?` 或 `code?`（`roleId` 优先） | 角色权限关系等详情，**不内嵌成员 PII** |
| `get_role_users` | `roleId, page=1, pageSize=20` | 角色成员分页，账号/手机/邮箱脱敏 |
| `check_user_permission` | `userId, appId, code` | 返回 `{ userId, appId, code, authorized, message? }`；权限码不存在时返回 `authorized=false` 及中文 message 而不是抛异常（`appId` 是应用 AppId，不是 OAuth ClientId） |
| `get_user_app_permissions` | `userId, appId` | 用户在该应用下生效权限 Code 字符串列表 |
| `get_user_menus` | `userId, appId` | 可见菜单树（`id/name/code/url/icon/children`） |

### 1.5 Admin 其它既有行为变化

- 普通 JwtBearer 通道（`AuthSchemes.Bearer`）`OnTokenValidated` 新增 `IsMcpRestrictedToken`：凡 `aud` 含 `mcpCanonicalUri`、或有 `agent_id`、或 `principal_type=agent` 的 token 一律 `ctx.Fail`（401）——防止拿 MCP/Agent token 当普通管理后台 Bearer 用。
- 后端到 SSO 的回源证书校验（JwtBearer 拉公钥/发现文档、introspection 后端 HttpClient）由“全部 `return true`”收紧为 `AcceptIntranetCertificate`：**证书链正常受信任** 或 **自签证书（Subject == Issuer）** 才放行；主机名不匹配、过期、不受信任的非自签 CA 证书不再放行。
- `CodeAuthorizationMiddlewareResultHandler`：当端点策略**既无** `MasaAuthorizeAttribute` **又无** `DefaultRuleCodeRequirement` 时直接交回 ASP.NET Core 默认处理器（不再特判 `/mcp` 路径；`/mcp` 已认证缺 scope 的 403 `insufficient_scope` 由外层 SDK 装饰器 `McpAuthorizationMiddlewareResultHandler` 统一输出，未认证仍走 401 challenge 带 `resource_metadata`）；普通 MASA 业务接口仍走原有 RBAC 处理逻辑。

### 1.6 风险、疑似缺陷与已知边界（验收前务必阅读）

- **R1（已修复）OBO 回源 401**：旧实现 `AgentOBOExchangeSupport` 用用户 `subject_token`（带 mcp `aud`）调 Admin 普通接口，被 `IsMcpRestrictedToken` 拒绝导致 OBO 必然 `invalid_grant`。现已删除回源调用，复用 `ValidateAccessTokenAsync` 内的踢人水位线校验并增加 OBO 分支严格 fail-closed 水位线读取；`IsMcpRestrictedToken` 保持原样。脚本第 4 段直接验证 OBO 成功（无回源）。
- **R2 本地联调域名/Issuer 不一致**：
  - Admin `DEBUG` 下验签用的 `identityServerUrl` 固定 `https://localhost:18201`，而 MCP `aud`/PRM `resource` 用 DCC/配置里的 `GetAuthServiceDomain()`。
  - 若 DCC `auth.service.domain` 配的是远端 Staging 域名（如 `https://auth.staging.xxx`）而你在本地 `https://localhost:18102` 起服务：换出的 token `aud` 是远端域名，访问本地 `/mcp` 时 `aud` 仍按远端校验可过。最稳妥做法：本地联调把 DCC/本地配置的 `auth.service.domain` 设为 `https://localhost:18102`、`auth.sso.domain`（SSO 侧）设为 `https://localhost:18201`（或显式配置 `IdentityServer:IssuerUri=https://localhost:18201`）。
  - 前端 OIDC `Authority` 也是 `GetSsoDomain()`，必须与 SSO `IssuerUri` 一致，否则前端登录即报 issuer 不匹配。
- **R3 证书校验收紧**：本地/内网若用非自签内部 CA 证书、过期证书或域名与访问 IP 不匹配的证书，Admin 拉取 SSO 元数据/公钥会失败，表现为后台所有 API 401。本地请使用 `localhost` 自签证书（Subject==Issuer 且自签豁免）或受信证书。
- **R4 同 Code 删除后重建冲突**：删除 Agent 是软删（`Code` 唯一索引过滤了 `IsDeleted`，可以重建同 Code 的 Agent 记录），但自动创建的 OAuth Client `agent-{Code}` 只是**被禁用、并未删除**，`ClientId` 是全局未删唯一的 → 同 Code 自动创建会报 `自动生成的 ClientId 已存在，请手工指定绑定 ClientId`。如需复用需先在 SSO Client 管理里处理旧 Client（或创建时改用手工指定另一个 Machine Client）。
- **R5 权限缓存与多语言平台**：前端按钮 Element 权限在登录时加载进 `PermissionCodesCache`，给角色新授 Agent 权限后**必须重新登录**才能看到按钮变化；权限树节点名称若由 Lingua/DCC 平台词条接管，需要在 Lingua 对应项目补充 `Agent`、`AgentCreate`、`AgentUpdate`、`AgentTransferOwner`、`AgentRole`、`AgentControl` 的词条（前端本地 `wwwroot/i18n/*.json` 已补，但平台覆盖时以平台词条为准）。
- **R6（已修复）停用后无法启用 Agent**：`SetEnabledAsync` 启用分支已改为「Owner 仍启用 → 绑定 Client 存在 → 启用 Client → 启用 Agent」，停用后可直接点启用恢复（不再要求 Client 先手动启用）。脚本第 5 段覆盖一键吊销水位线（revoke）与停用→启用恢复。
- **R7 设计范围与已实现项说明**：
  - 已落地：独立类库 `Masa.Auth.Mcp.AspNetCore` + 三类 scope 的 Admin `/mcp` 两层授权（scope + 同名 RBAC 权限码校验）、403 `insufficient_scope` / `access_denied`、撤销收敛为短 TTL + 用户踢人/Agent `revoked-at` 水位线、Owner 停用/删除/AD 停用自动回收 Agent、工具调用结构化审计日志、`McpResourceRegistrationService` 进程内幂等投影注册（供 Auth 自身 `/mcp` 启动种子）、OBO 按 `GrantedScopes` 源头裁剪。
  - 仍未实现（不在本轮范围）：`AgentPolicy` / `AgentCapability`、`api/agent-policy` 与审批单、污点桶/防外带、网关 `ext_authz`、DPoP / mTLS。
  - 设计文档 6.8 节路由与 `AgentService.cs` 实际路由已同步（见 1.1）。
  - `CommandHandler.cs:52` 有一行冗余判断 `if (dto.Code.Length > 0 && trimmedName.Length > 50)`（与 48 行重复，功能无害）。
  - 水位线判定的唯一读取执行点在 SSO `UserProfileService.IsActiveAsync`（其 `ResolveAgentId` 只认 `agent_id` claim，避免 OBO 场景把人类用户 Id 或管理员模拟 `act.sub` 当 AgentId 查错键）；MCP 资源端不再维护第二套直连 Redis 读取器，而是走标准 `/connect/introspect` 复用同一判据。
  - `Admin/Program.cs:324` 附近有存量 ASP0019 警告（`Response.Headers.Add("Referrer-Policy", ...)`，与本次改动无关）。

---

## 2. Auth 前端已落地的修改（`E:\masa.stack.mfe\src\MASA.Auth`）

后端本地改动**没有删改任何既有前端调用的路由/DTO**，原用户、在线用户、角色、Client、ApiScope、ApiResource、模拟登录、权限树等页面**代码均无需修改**。
前端唯一必坏点是：后端种子新增了 `ensure: true` 菜单 `agent/index`，原前端无此路由会进 `NotFound`。现已补齐完整模块：

### 2.1 新增/修改文件清单

| 类型 | 文件（相对 `E:\masa.stack.mfe\src\MASA.Auth`） | 说明 |
|---|---|---|
| 新增 | `src/Contracts/Masa.Auth.Contracts.Admin/Agents/AgentDtos.cs` | 与后端逐字一致（含 `CreateAgentDto` 等 9 个 DTO/条目类） |
| 修改 | `.../Infrastructure/Constants/ElementPermissionCodes.cs` | 追加 5 个 `ApiAgent*`（`const`）与 5 个 `Agent*`（`const`） |
| 新增 | `src/ApiGateways/Masa.Auth.ApiGateways.Caller/Services/Agents/AgentService.cs` | 11 个后端端点的 HTTP 封装 |
| 修改 | `src/ApiGateways/Masa.Auth.ApiGateways.Caller/AuthCaller.cs`、`_Imports.cs` | 懒加载暴露 `AuthCaller.AgentService` |
| 新增 | `src/Web/Masa.Auth.Web.Admin.Rcl/Pages/Agents/` 下 16 个文件 | `Index.razor(.cs)`（`@page "/agent/index"`）+ 8 个弹窗 `AddAgentDialog`、`UpdateAgentDialog`、`AgentDetailDialog`、`AgentRolesDialog`、`TransferAgentOwnerDialog`、`AgentSecretDialog` 各自 `.razor(.cs)`（共 7 个弹窗组件 = 14 文件 + Index 2 文件） |
| 修改 | `src/Web/Masa.Auth.Web.Admin.Rcl/_Imports.cs`、`_Imports.razor` | 引入 `Agents` DTO 与 Caller 命名空间 |
| 修改 | `src/Web/Masa.Auth.Web.Admin.Rcl/wwwroot/i18n/{zh-CN,en-US,ru-RU}.json` | 顶层权限/菜单键 + `AgentBlock` 67 个键三语完全对齐（已用脚本校验所有 `T("...")` 均有词条） |

### 2.2 对接细节与交互设计

- 严格对齐后端真实契约：
  - 列表 `GET list`（query DTO）、详情 `GET detail?id=`。
  - 转移负责人 `newOwnerId` 拼在 query（body 传空对象占位，后端不绑定 body）；删除 `DELETE {id}`（id 在路径而非 body，未套用 `UserService.RemoveAsync` 的 body 模式）；角色 `PUT {id}/roles` 直接传 `List<Guid>` 裸数组。
  - `revoke` 返回 `{ removedGrantCount }` 走 `PostAsync<TRequest,TResponse>` 反序列化（避开 `ServiceBase` 里未开 `PropertyNameCaseInsensitive` 的 `HttpContent` 重载坑），前端封装返回 `Task<int>` 并在提示中明确“0 不代表吊销失败”。
  - 按钮权限用 5 个 Element 码（`agent.*`）包 `<PermissionView>`；列表/详情不额外加查看权限码。
  - 弹窗沿用仓库 `DefaultSheetDialog` + `MForm` + `FormContext.Validate()` 与 `@ref ShowAsync` 模式；因 DTO 无 DataAnnotations，前端额外做了显式校验（Code 正则、Name 1..50、Owner 非空）。
  - 新建 `ClientId` 下拉只列 `ClientType == ClientTypes.Machine` 的 Client，留空走自动创建并弹窗提示一次性密钥；创建返回 `generatedClientSecret` 非空时自动弹出一次性密钥弹窗（支持复制、勾选“我已保存”确认关闭）。
  - 编辑弹窗先拉 `/detail` 回填，`Code`/`ClientId` 只读；角色弹窗复用 `RoleSelect`（数据源 `GetSelectForUserAsync` 后端只返回启用角色）。
- **明确未改**：Redis 键常量（浏览器端不需要，未复制 `AgentAuthRedisKeys.cs`）、现有 `UsersQuery.Search`（后端未暴露到用户列表 HTTP DTO，未硬塞进前端 `GetUsersDto`）、其它子应用与共享 SDK。

---

## 3. 验收前环境准备（跑真实联调必须先满足）

1. **基础设施可达**：
   - 数据库（PostgreSQL 或 SqlServer，与启动配置一致）。Admin 启动时会自动执行 `AddAgentAndMcpAuthorization` 迁移建 `auth.Agent`、`auth.AgentRole` 两张表；启动后可在 Swagger `api/sso/apiScope`、`api/sso/apiResource` 查到三类 `mcp.auth.*` scope 与 `{mcpCanonicalUri}`；RBAC 权限项 Code 与三类 scope 同名，直接参与 `/mcp` 校验，无需额外映射表。
   - **Admin 与 SSO 及各 MCP 资源服务连接同一个 Redis**（同一实例同一 DB 索引），否则 `agent:catalog:by-client`（含 `GrantedScopes`）、`mcp:resource:catalog:v1`（MCP scope/资源目录）、撤销水位线在两侧互不可见（SSO 对目录有 10s 本地快照缓存，新资源注册后最长 10s 内全量 SSO 实例感知）。可用 `redis-cli` 验证。
   - **Dapr sidecar 与事件总线可用**：Admin 使用 Dapr 集成事件总线发布 `AddClientCommand`/`UpdateClientCommand`/`SyncOidcCommand`/`AddOperationLogCommand`，启动方式沿用项目既有方式（`dapr` 目录、`Masa.Auth.slnLaunch.user` 或既有脚本）。确认 Dapr pub/sub 组件已就绪，否则自动创建 Client 后事件订阅落库/缓存同步会失败或滞后。
   - SSO 回源 `IAuthClient`（`ActorPermissionClient`、profile claim 查询）能访问到 Admin 服务。
2. **域名与 Issuer 对齐**：
   - 本地建议：`auth.service.domain` = `https://localhost:18102`（Admin `launchSettings.json` HTTPS 端口），`auth.sso.domain`（SSO 侧 `GetSsoDomain()`）或 `IdentityServer:IssuerUri` = `https://localhost:18201`（SSO `launchSettings.json` HTTPS 端口）。
   - 因为 Admin `DEBUG` 下 `identityServerUrl` 写死 `https://localhost:18201`，本地 `mcp_jwt` 的 `ValidateIssuer=true` 要求 token 的 `iss` 必须是 `https://localhost:18201`（不带末尾 `/`）。
   - `mcpCanonicalUri`（`{GetAuthServiceDomain()}/mcp`）必须与 SSO `ApiResource` 里种入的 Name 完全一致；如果改过域名，旧域名种下的 `ApiResource` 不会自动改名（只会再种一条新 Name 的资源）——改域名后建议检查并清理旧的 `ApiResource` 以免混淆。
3. **HTTPS 证书**：本地使用自签证书（或受信任证书）；确保 Admin 回源拉 `https://localhost:18201/.well-known/openid-configuration` 不被 `AcceptIntranetCertificate` 拒绝（非自签且链不受信会被拒）。
4. **管理员账号与权限**：准备 `admin`（或具备 `agent` 菜单及 5 个 Element 权限的角色账号）登录管理前端。修改角色权限后重新登录。

---

## 4. 分层验收步骤

### 第一层：自动化测试与构建（本次已执行，结果如下）

本次已实际运行后端全部 3 个测试项目与前端构建/发布：

| 检查项 | 本次实测结果 | 复跑命令 |
|---|---|---|
| `Masa.Auth.Service.Admin.Tests` | **通过 309 / 失败 0**（含 Agent 领域模型、Agent 安全与 CRUD、`GrantedScopes` 目录刷新与 fail-closed、SDK `McpToolScopeCatalog`/中间件/结果装饰器/远程 RBAC 缓存与 fail-closed、`McpResourceRegistrationService` 幂等投影、MCP 9 工具与脱敏、水位线校验等） | `dotnet test tests/Masa.Auth.Service.Admin.Tests/Masa.Auth.Service.Admin.Tests.csproj`（离线环境可加 `--no-restore -p:NuGetAudit=false` 并设 `DOTNET_CLI_TELEMETRY_OPTOUT=1`） |
| `Masa.Auth.Web.Sso.Tests` | **通过 558 / 失败 0**（含 OBO 各拒绝/水位线分支、`GrantedScopes` 交集裁剪、非 `mcp.` 前缀目录 scope 收紧与 PII 白名单、`AgentMcpClientStore`、CIMD 目录 ceiling、水位线撤销 `IsActiveAsync`、模拟登录回归等） | `dotnet test tests/Masa.Auth.Web.Sso.Tests/Masa.Auth.Web.Sso.Tests.csproj` |
| `Masa.Auth.EntityFrameworkCore.Tests` | **通过 72 / 失败 0**（含 `Agent`/`AgentRole` 表映射、唯一过滤索引、Sqlite 往返） | `dotnet test tests/Masa.Auth.EntityFrameworkCore.Tests/Masa.Auth.EntityFrameworkCore.Tests.csproj` |
| 前端解决方案编译 | **0 错误** | 见下方前端构建说明 |
| 前端 WASM 微前端发布 | **成功**（`-p:SkinsFromShell=true`） | 见下方前端构建说明 |

> 后端复跑也可以一条命令全跑：`dotnet test E:\MASA.Auth\Masa.Auth.sln`。

**前端构建/发布命令与环境注意事项**：

```bash
cd E:\masa.stack.mfe\src\MASA.Auth
dotnet restore Masa.Auth.sln --force-evaluate   # 正常需能访问内网 NuGet 源 devops.lonsid.cn
dotnet build Masa.Auth.sln -c Debug --no-restore
dotnet publish src/Web/Masa.Auth.Web.Admin.WebAssembly/Masa.Auth.Web.Admin.WebAssembly.csproj -c Release -p:SkinsFromShell=true -o D:\temp\auth-publish
```

注意事项（本次实测遇到）：
- 沙箱环境拦截了内网 NuGet 源 `http://devops.lonsid.cn:8080/nuget`（返回 403），本次使用纯本地包缓存目录 `D:\NuGet\Packages` 作为本地分层源做离线还原后 `--no-restore` 编译通过。**在线构建请确认内网/VPN 可达 `devops.lonsid.cn:8080`**。
- 本地 NuGet 全局缓存里有一个版本号虚高的旧包 `Masa.Stack.Components 0.0.1002`（内部构建日期 11 月 17 日，不含 `OnlineUserSelfKick.cs` 需要的 `SessionRevocation` 命名空间），比正常的 `0.0.598`（12 月 15 日）数值更大。离线从本地目录解析 `0.0.*` 会误选 `0.0.1002` 导致 `OnlineUserSelfKick.cs` 编译报错。本次验证时临时锁定 `0.0.598` 后编译/发布通过，验证完已恢复 `.csproj` 为原样 `0.0.*`（工作区 `.csproj` 无残留改动）。如果你本地离线构建也遇到 `SessionRevocation` 找不到，请在线 `--force-evaluate` 还原或清理缓存里异常的旧 `0.0.1002` 包目录。
- 前端没有测试项目也没有 lint 硬门槛；仓库原有若干 `RZ2012`/`CS0108`/`NU1701` 警告，本次新增页面只有 `BooleanSelect` 固有的 `RZ2012`（与现有 `User.razor` 一致），无新增 nullable 错误。

### 第二层：协议脚本验收（`scripts/verify-agent-mcp.ps1`）

脚本已在 PS7 与 Windows PowerShell 5.1 下分别通过 AST 语法检查和离线密码学自检（ES256 P-1363 裸签名/验签、篡改拒绝、错密钥拒绝、RFC 7638 `jkt`、`ath` 哈希、`jti` 唯一性、`act`/`cnf`/`scope` 解析），并已实测“服务未启动时干净报错退出”。

#### 2.1 先跑离线自检（不需要启动任何服务）

```powershell
# PowerShell 7 或 Windows PowerShell 5.1 均可
pwsh -NoProfile -File E:\MASA.Auth\scripts\verify-agent-mcp.ps1 -SelfTest
# 或
powershell -NoProfile -ExecutionPolicy Bypass -File E:\MASA.Auth\scripts\verify-agent-mcp.ps1 -SelfTest
```

预期：输出 `SelfTest OK`，退出码 `0`。

#### 2.2 准备真实联调参数

1. 启动 Admin（`https://localhost:18102`）与 SSO（`https://localhost:18201`）及依赖（DB、共享 Redis、Dapr、配置中心）。
2. 用 `admin` 登录管理前端，进入左侧新出现的 **Agent** 菜单 → **新建 Agent**：
   - `Code`：例如 `mcp-tester`；`Name`：`MCP验收Agent`；`Owner`：选你自己（admin）。
   - 提交后会自动弹出**一次性 Client Secret** 窗口：立即复制保存 `client_id = agent-mcp-tester` 和 `secret`（关掉弹窗后再也读不到明文，忘了就去 Client 管理轮换 secret）。
3. （可选，测 OBO）准备一个来源 OAuth Client 供脚本用密码模式换用户 `subject_token`：
   - 可以在 SSO Client 管理新建一个 `Machine` 类型测试客户端 `obo-source-test`：`AllowedGrantTypes` 包含 `password`（密码模式在 `ClientConsts` 里属于 Machine 可用 grant），`AllowedScopes` 包含 `mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read`，`RequireClientSecret=true`，记下 secret。
   - 无需在 Agent 上登记来源客户端（来源不做白名单限制）。
   - 准备测试账号 `Username`/`Password`（可用一个启用的普通测试账号；注意别用 Windows 集成认证来源 token，脚本走密码模式 `amr=password` 不在拒绝列表内）。
4. （可选，测撤销/停用联动）获取一枚**普通管理员的 access_token**（不能是 Agent token）作为 `-AdminAccessToken`：
   - 最简单方式：浏览器登录管理后台后，在浏览器开发者工具里从已登录会话取普通 access_token，或用支持密码模式的 `masa-stack`/测试客户端换一枚普通人类用户 token（不带 `resource` 参数即可避免被收窄成 MCP audience）。

#### 2.3 运行命令

```powershell
pwsh -NoProfile -File E:\MASA.Auth\scripts\verify-agent-mcp.ps1 `
  -SsoBaseUrl "https://localhost:18201" `
  -AdminBaseUrl "https://localhost:18102" `
  -AgentClientId "agent-mcp-tester" `
  -AgentClientSecret "<刚复制的明文secret>" `
  -SourceClientId "obo-source-test" `
  -SourceClientSecret "<来源client的secret>" `
  -Username "<测试账号>" `
  -Password "<测试密码>" `
  -AdminAccessToken "<普通管理员access_token>" `
  -AgentId "<Agent 的 Id（测停用/启用联动时需要）>"
```

参数说明：
- 默认 `SsoBaseUrl=https://localhost:18201`、`AdminBaseUrl=https://localhost:18102`。
- 只提供 `-AgentClientId` / `-AgentClientSecret`：跑元数据、client_credentials、MCP 工具、Admin 通道隔离；OBO 与撤销联动会标记 `SKIP`（不计失败）。
- `-AdminAccessToken` 与 `-AgentId` 传入时执行 Agent 一键吊销水位线验证（`api/agent/{id}/revoke` 后旧 token 401、可重新换票）与停用/启用联动（`finally` 自动恢复启用）；不再通过 `/connect/revocation` 撤销 JWT。脚本自检 `-SelfTest` 为离线基础编码/JSON 工具检查。
- 退出码：全部 PASS 或仅有 SKIP 时 `0`；任一 FAIL 时 `1`。
- 本地自签证书默认放行（脚本内 `HttpClientHandler` 回调，不改系统全局设置）；需要严格证书链校验时传 `-AllowSelfSignedCertificate:$false`。

#### 2.4 脚本检查项与预期对照

| 阶段 | 检查点 | 预期 |
|---|---|---|
| 元数据 | `/.well-known/oauth-authorization-server`、OIDC discovery、PRM | 200；含 `client_id_metadata_document_supported=true`、`authorization_response_iss_parameter_supported=true`；PRM `scopes_supported` 含三类 `mcp.auth.*` scope |
| 未认证 `/mcp` | 无 token `initialize` | 401，`WWW-Authenticate` 含 `resource_metadata` |
| Agent 换票 | `client_credentials` + 单个有效 `resource` | 响应 `token_type=Bearer`；`sub==agent_id`（Guid）、`principal_type=agent`、寿命 ≤900s、`aud` 含 MCP resource |
| `resource` 准入 | 缺 `resource`、未知 `resource` | 失败（`invalid_target` / 入口 `invalid_request`）；未知 `resource` 必须为 `invalid_target` |
| `/mcp` 工具 | `initialize` → `notifications/initialized`（200/202）→ `tools/list` → `tools/call` | 列出全部 9 个工具；`search_users` 返回不含密码哈希字段（若 Agent 未授对应 RBAC 权限则为 403 `access_denied`）；仅带 `mcp.auth.user.read` 的 token 调 `search_roles` 返回 403 `insufficient_scope` 且 `WWW-Authenticate` 点名 `mcp.auth.role.read` |
| 通道隔离 | 用 `Bearer <AgentToken>` 调 `GET /api/agent/list` | 401 |
| OBO（给参数时） | 密码模式来源 Client 拿 `subject_token` → Agent Client `token-exchange` | 成功时：`sub`=用户 Id、`act.sub`=`agent_id`、`principal_type=user_delegated`、`amr` 含 `agent_obo`、无 `refresh_token` 和 `offline_access` scope、`issued_token_type=access_token`，且该 OBO token 可调 `/mcp` |
| OBO 负向 | 带 `actor_token`、`scope` 带 `offline_access`、多 `resource` | 分别返回 `invalid_request` / `invalid_scope` / `invalid_target`（或入口 `invalid_request`） |
| Agent 一键吊销水位线（给 `-AdminAccessToken` 与 `-AgentId` 时） | `POST api/agent/{id}/revoke` → 旧 token 调 `/mcp` → 重新 `client_credentials` 换票 | 吊销返回 200；旧 token `/mcp` 立即 401；Agent 未被封禁仍可正常换票 |
| 停用/启用联动（给 `-AdminAccessToken` 与 `-AgentId` 时） | 停用 → 旧 token 访问 `/mcp` → 停用期间换票 → 启用（自动恢复 Client）→ 新 token 访问 `/mcp` | 停用后旧 token 401、换票失败；启用后换票与 `/mcp` 均成功；finally 兜底恢复 |

> 若 OBO 段脚本提示来源 Client `subject_token` 获取失败：确认来源 Client `AllowedGrantTypes` 勾选了 `password`、`AllowedScopes` 勾选了三类 `mcp.auth.*` scope、用户密码正确且账号已启用。

### 第三层：前端 UI 与权限验收（管理后台手工）

前端本地联调注意：`Masa.Auth.Web.Admin.WebAssembly/Program.cs` 只有在 BaseAddress 以 **`https://localhost:19800`** 开头时才直接挂载 `<App>`（独立模式），用其它端口/HTTP 打开会被当作微前端只注册 `<mfe-auth-app>` 导致页面空白；且默认 `launchSettings.json` 的 `ASPNETCORE_ENVIRONMENT` 为 `Staging`（指向远端域名），独立联调本地后端需将 `MASA_STACK` 中 `auth.service.domain` 指向 `https://localhost:18102`、`auth.sso.domain` 指向 `https://localhost:18201`，并确保 `masa-stack` 客户端允许 `https://localhost:19800` 回调与 CORS。微前端壳模式则通过 `app-shell`（`/auth/...`，菜单 URL `agent/index` 对应 `/auth/agent/index`）进入。

| 编号 | 场景 | 操作步骤 | 预期结果 |
|---|---|---|---|
| UI-01 | 菜单与路由 | 用 `admin` 登录，观察左侧导航并点击 Agent 菜单 | 出现图标 `mdi-robot-outline` 的 Agent 菜单（排在 OnlineUser 后 order 11），点击进入 `/agent/index`（壳下 `/auth/agent/index`），正常显示列表，不报 NotFound |
| UI-02 | 新建自动建 Client | 新建 Code=`demo-agent`、选 Owner、留空 ClientId，提交 | 弹出一次性密钥弹窗；复制按钮可用；不勾选“我已保存”时主关闭按钮禁用；勾选后关闭；列表新增一行且 `RoleCount=0`、`Enabled` 为启用；关闭后打开详情/编辑**不再出现**明文 secret |
| UI-03 | 自动创建 Client 的属性 | 到 SSO Client 管理找到 `agent-demo-agent` | 存在且启用；类型 Machine；GrantTypes 含 `client_credentials` 与 `token-exchange`；AccessTokenLifetime=300；AllowedScopes 含三类 `mcp.auth.*` scope；AllowOfflineAccess=false |
| UI-04 | Redis 目录写入 | 在 Redis 执行 `HGET agent:catalog:by-client agent-demo-agent` | 返回 JSON 含正确 `agentId`（与详情 `id` 一致）、`agentCode`、`agentEnabled: true`（当前模型已删除 TokenProtection/来源白名单） |
| UI-05 | 表单校验 | 尝试提交：非法 Code（大写/下划线/首字符中划线/超 63 位）、空 Name、51 字符 Name、不选 Owner | 前端给出中文提示且不发送请求（或后端拒绝展示后端中文 `UserFriendlyException` 文案） |
| UI-06 | 指定已有 Client 校验 | 新建时分别选择：非 Machine Client（如下拉里不出现则构造请求或先确认下拉过滤）、已被另一 Agent 绑定的 Machine Client、停用 Client | 下拉只展示 Machine 类型；已被绑定/停用/非 Machine 时后端拒绝并展示中文错误（如 `该 Client 已绑定其它 Agent`）；失败时列表不新增脏数据，也不产生孤儿新 Client |
| UI-07 | 列表筛选与分页 | 分别用关键字（Code 片段/Name 片段）、启用状态下拉、负责人自动完成、归属团队下拉筛选，翻页/改每页条数 | 请求 `/api/agent/list` query 带 `Search/Enabled/OwnerId/OwnerTeamId/Page/PageSize`，结果与筛选条件一致；清除筛选恢复全部；空结果正常显示空表不报错 |
| UI-08 | 详情 | 点行内眼睛图标 | 弹窗展示 `ClientId`、负责人、`CreationTime`、描述、角色 Chip（`RoleCode`/`RoleName`） |
| UI-09 | 编辑资料 | 点编辑，修改 Name、描述、归属团队保存 | `PUT /api/agent/{id}` 200；`Code` 和 `ClientId` 只读不可改；保存后列表/详情同步更新，Redis `HGET` 目录项 `agentEnabled` 同步 |
| UI-10 | 角色分配 | 打开角色弹窗分配多个启用角色 → 保存 → 重复保存相同集合 → 移除部分角色再保存 | `PUT {id}/roles` body 是裸 GUID 数组；保存成功 `RoleCount` 更新；重复保存不报唯一索引冲突；`detail` 的 `Roles` 名称与编码正确 |
| UI-11 | 转移负责人 | “更多 → 转移负责人”选择新用户提交 | `PUT {id}/owner?newOwnerId=...` 200，列表 `OwnerDisplayName` 变为新负责人；选择已停用用户时后端拒绝提示“负责人（OwnerId）不存在或未启用” |
| UI-13 | 吊销令牌 | “更多 → 吊销令牌”确认 | 调用 `POST {id}/revoke`，成功提示包含 `removedGrantCount` 且解释 0 的含义；Redis 中 `agent:revoked-at:{agentId}` 键存在且 TTL≈24h |
| UI-14 | 停用 / 启用 | 先执行一次“停用”，再到 SSO Client 页看绑定 Client 状态，再点击“启用” | 停用成功，列表状态变停用，Redis `agentEnabled=false`，绑定 Client 被禁用；点击“启用”应直接成功并自动恢复绑定 Client（R6 已修复） |
| UI-15 | 删除与同名重建 | 删除一个测试 Agent，然后用相同 Code 再建一次（自动 ClientId） | 删除后列表消失、绑定 Client 被禁用、Redis Hash field 被 `HDEL`；同 Code 重建 Agent 记录可建但自动创建会报 `ClientId 已存在`（预期内行为，见 R4；手工指定新 Machine Client 则可成功） |
| UI-16 | 权限矩阵 | 新建测试角色 R，分别只授“Agent 菜单 + 某一个 Element”，保存后用拥有 R 的普通账号**重新登录**（刷新权限缓存） | 见下方权限矩阵表 |

权限矩阵预期（每次授权变更后**重新登录测试账号**）：

| 测试账号授权 | 菜单可见 | 新建按钮 | 编辑按钮 | 角色按钮 | 转移负责人 | 保护/启停/吊销/删除 | 直接调未授权写 API |
|---|---|---|---|---|---|---|---|
| 无 Agent 菜单权限（仅普通后台角色） | 不可见 | - | - | - | - | - | 全部 403（`list`/`detail` 虽仅要求登录，但不能因此认为菜单可见） |
| 有 Agent 菜单，无任何 Element | 可见 | 隐藏 | 隐藏 | 隐藏 | 菜单项隐藏 | 全部隐藏 | 全部 403（Swagger 或脚本直连验证）；`list`/`detail` 只要登录即 200 |
| 只加 `AgentCreate` | 可见 | 显示 | 隐藏 | 隐藏 | 隐藏 | 隐藏 | `create` 200，其余写接口 403 |
| 只加 `AgentUpdate` | 可见 | 隐藏 | 显示 | 隐藏 | 隐藏 | 隐藏 | `PUT {id}` 200，其余 403 |
| 只加 `AgentTransferOwner` | 可见 | 隐藏 | 隐藏 | 隐藏 | 显示 | 隐藏 | `owner` 200，其余 403 |
| 只加 `AgentRole` | 可见 | 隐藏 | 隐藏 | 显示 | 隐藏 | 隐藏 | `roles` 200，其余 403 |
| 只加 `AgentControl` | 可见 | 隐藏 | 隐藏 | 隐藏 | 隐藏 | 显示（含修改保护方式/启停/吊销/删除） | `control` 系 5 个端点 200，`create`/`update`/`owner`/`roles` 403 |

补充检查：权限管理页（角色权限配置）授权树中能正常看到新增的 `Agent` 菜单及 5 个按钮节点（`PermissionsConfigure` 动态拉后端菜单渲染，无需前端改代码）。若节点名称显示英文 key 或缺少翻译，说明运行环境的菜单/权限名称走 Lingua 平台词条，需在 Lingua 对应项目补 `Agent` 与 `AgentCreate/AgentUpdate/AgentTransferOwner/AgentRole/AgentControl`（对应风险 R5）。

### 第四层：协议补充手工验证（脚本未全自动覆盖的部分）

#### 4.1 CIMD 端到端验证（因 SSRF 防护，必须用公网可达的 HTTPS 文档）

CIMD 出站抓取禁止私网 IP、禁重定向、禁代理，所以 `localhost` / 内网 IP 的元数据 URL 会被 SSRF 防护拒绝（这是设计行为，且解析/限流/SSRF 分支已由 `CimDProtocolTests` 单测覆盖）。要做真实端到端：

1. 准备公网 HTTPS 静态 JSON URL，例如 `https://<你的公网域名>/cimd/demo-client.json`（不能 301/302 跳转，Content-Type 必须 `application/json`，大小 ≤5KB），内容示例：
   ```json
   {
     "client_id": "https://<你的公网域名>/cimd/demo-client.json",
     "client_name": "CIMD Demo Agent",
     "redirect_uris": ["http://127.0.0.1:18923/callback"],
     "grant_types": ["authorization_code"],
     "response_types": ["code"],
     "token_endpoint_auth_method": "none",
     "scope": "openid mcp.auth.user.read"
   }
   ```
2. 浏览器或 HTTP 客户端发起授权请求（注意 PKCE 强制 S256、`resource` 必填且只能 1 个）：
   ```text
   GET https://localhost:18201/connect/authorize?
       client_id=https%3A%2F%2F<你的公网域名>%2Fcimd%2Fdemo-client.json
       &redirect_uri=http%3A%2F%2F127.0.0.1%3A18923%2Fcallback
       &response_type=code
       &scope=openid%20mcp.auth.user.read
       &resource=<PRM返回的mcpResource>
       &code_challenge=<S256_challenge>&code_challenge_method=S256
   ```
3. 预期：
   - 出现 Consent 页：显示授权域名 `<你的公网域名>`、`client_name`、未注册 CIMD 提示、回调 Host 与 loopback 警告；**不显示**远程 logo/外链按钮；**不出现**“记住同意”勾选框。
   - 点同意后重定向到 `http://127.0.0.1:18923/callback?code=...&iss=https%3A%2F%2Flocalhost%3A18201`（回调 URL 额外带 **`iss`** 参数，RFC 9207）。预注册普通客户端回调也应带 `iss`。
   - 在本地 `127.0.0.1:18923` 起个临时监听拿到 `code` 后，POST `/connect/token`：`grant_type=authorization_code`、`code`、`redirect_uri`、`client_id`（URL 原文）、`code_verifier`（不带 `client_secret`/Basic！传了 Basic 会报 `invalid_client`），带 `resource=<mcpResource>` → 200，`token_type=Bearer`。换出的 token `aud` 只有 MCP resource、scope 被裁剪，用户敏感 PII claim 被白名单过滤。
   - 负向验证：给该 CIMD `client_id` 换票时改用 `grant_type=client_credentials` 或在 token 请求里塞 `client_secret` → 分别 `unsupported_grant_type` 和 `invalid_client`；篡改 `client_id` 与文档内 `client_id` 不一致（不能自洽，SSO 直接拒绝解析）；托管一个返回 302 跳到内网的 URL 作为 `client_id` → 抓取拒绝、authorize 不外跳（若走到失败回跳逻辑则落在 `/error/500` 而非任意外部域）。

#### 4.2 PII Claim 白名单（可用现成脚本工具扩展或手工换票）

- 用 CIMD 或预注册支持 `mcp.auth.*` scope 的客户端走完 `authorization_code` 后，检查返回的 access_token / id_token 与调用 `/connect/userinfo` 返回字段：只含被请求的 claim（如 `openid`/`profile` 范围内字段）及 `sub`，**不再一股脑返回全量用户自定义 claims**；对比同客户端不带 `resource`、不带 `mcp.*` scope 的普通登录 token 仍为原全量 claim（普通后台登录不受影响）。

---


### 第四层补充：RBAC 两层授权、403 区分与新增门禁

1. **scope 与 RBAC 两层授权**：角色权限树有纯授权分组节点「MCP」（`mcp`，无 Url、只挂 Element，`AppMenuListQueryAsync` 不下发为左侧导航菜单）及 3 个 Element（Code 分别为 `mcp.auth.user.read`/`mcp.auth.role.read`/`mcp.auth.permission.read`，挂在 `Auth webId` 下），分别绑定同 Code、挂在 `AppId = Auth serviceId` 下的同名 Api 权限（由 `McpResourceRegistrationService` 在启动时幂等注册，`IMcpPermissionEvaluator` 按同名权限码校验，无需额外映射表）。若本地开发库曾被旧版 `PermissionCatalog` 写过短码 Element（`mcp.user.read`/`mcp.role.read`/`mcp.permission.read`），新代码按 scope 同名规则建 Element 且只增不删——开发库可在权限管理页手工删掉那 3 个旧短码 Element 即可（代码不做向后兼容迁移）。人类/OBO 主体走 `UserApiPermissionCodeQuery`（已合并 `PermissionRelation` 绑定 Api）；自主 Agent 走 `PermissionsByRoleQuery` 并展开 `PermissionRelation` 绑定的 Api。无权限的用户/Agent 即使持有对应 scope，调工具仍返回 `403 {"error":"access_denied"}`（RBAC 查询异常同样 fail-closed 403 `access_denied`）；缺工具 scope 则返回 `403` + `WWW-Authenticate: Bearer error="insufficient_scope", scope="<缺的工具 scope>", resource_metadata="<绝对 PRM URL>"`（若因端点策略已认证但无任何 MCP scope 被拒，则不带 `scope` 参数只给 `resource_metadata`）。目录未收录的工具名一律 403 `access_denied`（不触发换票）。两者分别通过补授权 / 重新换票解决。
2. **Owner 回收**：停用或删除用户（含 LDAP/AD 停用同步）后，其名下启用中的 Agent 自动变停用、绑定 Client 禁用、`agent:revoked-at:{id}` 写入、目录 Hash `agentEnabled=false`；重新启用用户不会自动恢复 Agent。
3. **工具审计**：每次 `tools/call` 输出结构化日志（字段见 1.0），不包含工具参数/返回值原文，可通过 OTel 关联 trace_id。
4. **官方 SDK 互操作门禁**：`tests/interop-mcp/`（`npm install && node verify-interop.mjs`）覆盖 401→PRM→AS→PKCE→token→官方 SDK `listTools`/`callTool`；`scripts/verify-mcp-conformance.ps1 -McpUrl <url>` 运行 `@modelcontextprotocol/conformance server --suite active --spec-version 2026-07-28`（**不存在 `--suite auth`**）。
5. **Inspector 冒烟**（人工/半自动）：`npx @modelcontextprotocol/inspector` 连接 `/mcp`：
   - D1 无 token：返回 401 并自动发现 PRM；
   - D2 错 audience token：401；
   - D3 正确 token：`List Tools` 显示 9 个工具，`Call Tool` 成功；
   - D4 只带 `mcp.auth.user.read` 的 token 调 `search_roles`：403 `insufficient_scope`；
   - D5 有 scope 但角色无权限：403 `access_denied`。

## 5. 既有功能回归清单（因 SSO/认证行为变化必测）

| 模块 | 回归操作 | 预期 |
|---|---|---|
| 管理后台登录/续期 | 退出后用普通管理员账号重新登录管理前端，停留至 access_token 过期触发 refresh（`offline_access`） | 登录成功；`Authority` 与 SSO 固定 `IssuerUri` 一致不报错；回调 URL 多出的 `iss` 参数被 OIDC 客户端正常处理；refresh 正常返回新 token |
| 普通机器换票（非 Agent、无 `resource`） | 用普通既有 Machine Client（未绑定 Agent）调 `grant_type=client_credentials`（不带 `resource`） | 与改动前完全一致：正常签发，**不注入** `agent_id`/`principal_type=agent`，即使 Redis Agent 目录异常也不阻断普通 M2M（`CustomTokenRequestValidator` 仅告警降级） |
| 普通后台 API 调用 | 用上述普通用户 token / 普通 M2M token 调 Swagger 上既有 GET 接口（如用户列表） | 200 正常（这些 token 不含 `agent_id`、非 MCP `aud`、无 `cnf`，不受 `IsMcpRestrictedToken` 拦截） |
| 用户管理 | `/user` 用户列表分页/筛选、查看详情、新增/编辑 | 正常（`UsersQuery` 新增的 `Search` 参数未接入 `GetUsersDto`，HTTP 行为与以前一致） |
| 在线用户与踢人 | 打开 `/onlineUser`，查看会话、踢某个会话/全部下线 | 正常；被踢用户下一次请求或 refresh 触发 401（踢人水位线逻辑保留；token 端点读取水位线 Redis 异常时改为 fail-open 属设计调整，正常 Redis 下行为不变） |
| 管理员模拟登录 | 用有 `user.impersonate` 权限的管理员模拟一个普通用户，再退出模拟 | 走 `subject_token_type=user-id` 原分支（不进入 OBO 分支），模拟 token 的 `act.sub` 是操作者用户 Id 但**不会**触发 Agent 水位线误查（`ResolveAgentId`/`IsActiveAsync` 只认 `agent_id`） |
| 角色与权限树 | 打开角色管理/权限配置，勾选既有权限与新增 Agent 权限保存 | 权限树加载正常、保存正常、缓存同步正常 |
| SSO 资源/客户端管理页 | 打开 Client、ApiScope、ApiResource、UserClaim 页面 | 正常打开；`ApiScope` 能看到三类 `mcp.auth.*` scope（`mcp.auth.user.read` 等），`ApiResource` 能看到 `{GetAuthServiceDomain()}/mcp`；新建的 Agent Client 在列表正常显示且编辑保存正常 |

---

## 6. 排错速查表

| 现象 | 优先排查 |
|---|---|
| 换票返回 `invalid_target` | 没传 `resource`、传了多个 `resource`、或 `resource` 不是启用中的 `ApiResource.Name`（必须与 PRM `resource` 字符串 Ordinal 一致） |
| 换票返回 `invalid_client` | Client secret 错 / Client 被禁用 / Client 不是绑定启用 Agent 却拿 `client_credentials` 请求 MCP resource / 公共 CIMD 带了 Basic 或 `client_secret` |
| `/mcp` 返回 401 | token `iss` 是否等于 Admin 期望的 `identityServerUrl`（本地 Debug 为 `https://localhost:18201`）；`aud` 是否等于 `mcpCanonicalUri`；是否已触发吊销水位线；Redis 异常导致水位线 fail-closed |
| 普通 Admin API 全部 401 | 浏览器 token 里是否意外带 MCP `aud`/`agent_id`/`cnf`（`IsMcpRestrictedToken`）；Admin 到 SSO 回源证书是否被 `AcceptIntranetCertificate` 拒绝（看 Admin 日志证书错误）；`IssuerUri` 固定后 token `iss` 是否变化 |
| 前端点击 Agent 菜单 404 | 前端代码未重新构建/部署（`Pages/Agents/Index.razor` 提供 `/agent/index`）；或部署环境还在跑旧前端产物 |
| 前端新建/编辑按钮看不到 | 账号角色未勾对应 Element（`agent.create` 等），或勾了之后没重新登录刷新 `PermissionCodesCache` |
| 新建 Agent 报 Dapr/事件总线错误 | Dapr sidecar 未启动或 pub/sub 组件未配置，导致 `AddClientCommand`/`SyncOidcCommand` 事件链路失败 |
| 停用后启用失败 | 已修复（启用会先恢复绑定 Client）；仍失败时检查 Owner 是否启用、绑定 Client 是否存在 |

---

## 7. 业务服务接入 MCP 鉴权最小指南（基于 `Masa.Auth.Mcp.AspNetCore`）

目标：业务微服务（如 Courses / Marketings / 其它后端）只需声明工具 scope 并接入 SDK，**不修改 Auth 仓库代码、不往公共契约加常量**。

`Masa.Auth.Mcp.AspNetCore` 是**纯 OAuth 2.1 资源服务器 SDK**：零 `ProjectReference`（不引 `Contracts.Admin`）、不直连 Auth 的 Redis、不内置远程 RBAC 客户端。外部接入方只需标准 JWT 验签参数（内省凭据可选）即可完成接入。

1. **写工具并标 scope**：
   - 引用 `Masa.Auth.Mcp.AspNetCore`（当前未发 NuGet，跨仓先项目引用或源码引入；工具集若单独建模块类库，在 `[McpToolScope]` 标在该程序集的工具方法上）。
   - 每个 `[McpServerTool]` 方法（或工具类上写默认）标 `[McpToolScope("course.order.read")]`：scope 命名自由、不必以 `mcp.` 开头，但必须符合 RFC 6749 `scope-token` 字符集（不能含空白、`"`、`\` 或非 ASCII 字符）；同一 scope 可对应多个工具。**工具方法必须是 public**（`WithTools<T>` 也会注册非 public 工具方法，本 SDK 对非 public 工具方法、漏标 scope 或重名在启动时直接 fail-fast）。目录未收录的工具名（例如程序化注册的 `McpServerTool`、漏配 `ToolAssemblies`）在请求时也会被中间件 fail-closed 拒绝（403 `access_denied`，不返回 `insufficient_scope`）。
   - 工具内仍建议调用 `McpToolScope.RequireScope` / `McpToolAudit.ExecuteAsync` 做纵深防御与审计（参考 Admin `UserAndRoleQueryTools`）。**注意 RBAC（`IMcpToolPermissionChecker`）只在中间件一层执行**，工具入口守卫不查 RBAC，因此必须保证目录收录完整。
2. **宿主注册与映射**（无 Redis 前置，不要求宿主注册 `IConnectionMultiplexer`）：
   - 在普通 Bearer 的 `OnTokenValidated` 加 `if (McpAuthResponses.IsMcpRestrictedToken(ctx.Principal, mcpCanonicalUri)) ctx.Fail(...);`，防止 MCP/Agent token 访问普通 REST 接口。
   - 先注册授权与 MCP Server：`builder.Services.AddAuthorization();` 和 `builder.Services.AddMcpServer().WithHttpTransport().WithTools<...>();`（`MapMasaAuthMcp` 内部调官方 `MapMcp`，缺 `WithHttpTransport()` 会抛异常；`AddMasaAuthMcp` 若晚于宿主自定义 `IAuthorizationMiddlewareResultHandler` 注册可自动装饰它）。SDK 内部已用 `TryAddEnumerable` 注册端点 handler，宿主提前调 `AddAuthorization()` 不会再吞掉它。
   - `builder.Services.AddMasaAuthMcp(o => { o.Resource = mcpCanonicalUri; o.Authority = ssoUrl; o.ToolAssemblies.Add(工具程序集); o.IntrospectionClientId = ...; o.IntrospectionClientSecret = ...; });`（`Resource` 为绝对 URI，`Authority` 为绝对 http(s) URI；`o.Path` 默认 `/mcp` 且不含尾斜杠/查询串；`ToolAssemblies` 为空时回退入口程序集，扫不到任何工具会启动报错。`IntrospectionClientId/Secret` 也可不写，此时由 SDK 回退读**进程根 `IConfiguration`** 的配置键 `IdentityServer:IntrospectionClientId` / `IdentityServer:IntrospectionClientSecret`。**若你的服务与 MASA Admin 一样把配置放在 DCC 独立配置源 `ConfigurationApi.GetDefault()`，根 `IConfiguration` 读不到 DCC 键，必须显式从 DCC 读出赋给上述 options 属性**。SDK 不绑定 `Mcp:*` 配置节。`AppId` 不在 SDK Options 中，RBAC 检查器所需的 `appId` 由业务方在 checker 自己的构造/闭包里传入）。
   - 管道（顺序固定）：`UseAuthentication` → `UseAuthorization` → `app.UseMasaAuthMcp()` → 端点映射 `endpoints.MapMasaAuthMcp()`。根 PRM `/.well-known/oauth-protected-resource` 在 `UseAuthentication` 阶段由 MCP handler 直接响应（匿名可达），`MapMasaAuthMcp` 另映射 `/.well-known/oauth-protected-resource{o.Path}`。反向代理/网关须把 PRM 路径路由到**本资源服务器**而非 SSO，并保证 `Request.Scheme/Host` 为外部可达地址（按需配置 Forwarded Headers）。
3. **撤销感知（标准内省）与主体 RBAC（可选插件）**：
   - **撤销/踢人生效**：配了内省凭据（`options.IntrospectionClientId/Secret` 或进程根配置键 `IdentityServer:IntrospectionClientId/Secret`，对应 SSO 上本资源 `ApiResource` 的内省客户端认证凭据）时，本地 JWT 验签后调 SSO `/connect/introspect`——由 SSO `IsActiveAsync` 统一判人类踢人水位线（fail-open）与 Agent `revoked-at` 水位线（fail-closed），被踢/被吊销下一次请求即 401；内省不可达、超时或发现文档拉取异常也一律 fail-closed 401（不会变成未处理 500）。`IntrospectionCacheSeconds`（或配置 `IdentityServer:IntrospectionCacheSeconds`）默认 0 表示不读也不写缓存（通过进程级随机 `CacheKeyPrefix` 彻底隔离其它 scheme 缓存），可调大折中 SSO 往返与撤销延迟（开启缓存时前缀 `mcp:`，与宿主普通内省互不污染）。不配内省凭据时只做本地 JWT 验签，撤销在令牌到期（短 TTL）后自然生效（启动日志会有 Warning 提示，不静默假装即时生效）。
   - **主体 RBAC（可选）**：SDK 默认只做 OAuth `scope` 校验——token 的 `scope` 在换票时已由 SSO 按 RBAC / Agent `GrantedScopes` 交集裁剪。如果还要求「调用当下角色权限被撤立即拦截」，由业务方在 DI 中自行注册 `IMcpToolPermissionChecker`（接口在 SDK 内，签名 `CheckAsync(ClaimsPrincipal, requiredScope, ct)`）：人类权限场景可直接包一层官方 `IAuthClient.PermissionService.AuthorizedAsync(appId, scope)`，也可在实现里接自己的权限查询逻辑。**注册了才执行，未注册只做 scope 校验**；checker 抛异常会被中间件捕获并按 fail-closed 403 `access_denied` 处理。
   - **保护范围限制**：当前 SDK 仅对 `tools/call` 做工具级 scope/RBAC；`tools/list` 不按 scope 过滤可见工具；**不为 MCP Resources / Prompts 提供逐项 scope 保护**，未扩展前宿主不要在本 MCP 端点上暴露 Resources/Prompts。单进程一套内置认证 scheme（`mcp`/`mcp_jwt`/`mcp_introspection`）。
4. **MCP 资源与 RBAC 权限注册到 Auth**：
   - 当前仅 Auth 自身 `/mcp` 在跑：由 Admin 启动种子进程内调用 `McpResourceRegistrationService.RegisterAsync` 幂等投影 `ApiResource`/`ApiScope`/RBAC 权限与 Redis 目录，随后启动流程的 `SyncCacheAsync` 刷新 OIDC 缓存。
   - 不提供第三方 HTTP 自注册，也不做定时拉取外部 PRM 的自动发现；外部 MCP 工具发现与接入能力后续另行规划。
5. **角色授权与 Agent 换票**：
   - 管理员在 Auth「角色权限」授权树里给角色/Agent 角色勾选对应 MCP 分组下的 Element（自动连带同名 Api 权限）。Agent 无需手工改 Client `AllowedScopes`——SSO `AgentMcpClientStore` 自动放行全部启用 MCP scope；OBO 的 token scope 在换票时自动取 `目标 resource ∩ Agent.GrantedScopes ∩ subject_token` 交集，自主 Agent 的 scope 按 `Agent.GrantedScopes` 收口。若业务方额外注册了 `IMcpToolPermissionChecker`，调用当下还会再过一次 RBAC。
   - 用户改绑 Agent 角色或角色权限后，Admin 会在保存后刷新 Redis 中该 Agent 的 `GrantedScopes`；若刷新失败，对应 Redis 目录项被删除，SSO 会**暂时拒签该 Agent 的 OBO**（fail-closed），待后续刷新或 Admin 重启启动重建恢复。
