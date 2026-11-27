# 在线用户与踢人（IS4 grant-first 定稿）

> 状态：代码已实现、单元/集成测试通过；**真实环境端到端冒烟尚未执行**（见第 5 节），合并/发布前必须完成
> 定稿日期：2026-11-12（含评审修订：backchannel 脱离 HttpContext、按 sid 扇出、踢全部保留 user_consent、403 语义）
> 修订：2026-11-14（在线判定改用 `ConsumedTime` 聚合、`LastActiveAt`→`LastRenewedAt`、列表 `OnlyOnline`、
> `user_consent` 全分支保留、`GrantKey+SessionId` 400、水位线合并 MGET、App 实时性分层 SOP §7 与阈值联动告警、
> Reference Token + introspection 接入 §8）
> 修订：2026-11-14（App 踢人"分钟级收敛"：新增 refresh 时修剪已消费行、App 接入约定（§7）、客户端 AT 配置；
> **修复单活 App 会话策略因实体类型绑错而从未生效的问题**，见 §1；App 实时性措辞改为"AT 寿命内收敛"）
> 修订：2026-11-19 二（闸门 1 落地：资源服务"每请求校验"§9.7——Admin 的 JWT 验签后比对水位线，判据公式
> 收敛到 Contracts 的 `KickWatermark` 单一来源，与 SSO 钩子共用；`/session/status` 探测心跳端点恢复并移出
> `/connect/`（§9.2 决策记录）；IS4 ClockSkew 5 分钟事实与 SSO 侧 CORS 现状（Release 不处理、依赖网关）入档；新增 §10 功能全景）
> 修订：2026-11-19（被踢检测补强，见 §9：IS4 令牌校验钩子 `IsActiveAsync`、探测心跳端点 `GET /session/status`
> （轻量、零 Admin 依赖；曾以 userinfo 替代后依据更新而恢复，见 §9.2 决策记录）、refresh 回填 `sid`、
> `ClientUserSession` 空会话保护、登出页自动跳转；更正"Web 渠道近实时"的适用范围——
> 只对有服务端接收端的 Web 客户端成立，纯前端 SPA 靠 §9.2 的 /session/status 探测心跳）
> 修订：2026-11-20（踢人闭环再审计收尾：Components 的探测路径对齐为 `/session/status` 并锚定 60 秒节奏，
> 前端判定约定改成与 `SessionRevocationWatcher` 实际行为一致（§9.2，删去它没有的抖动 / 暂停 / 去重 / 续期确认）；
> 闸门 1 拆出 `KickWatermarkValidator.cs`、加 300ms 读取上限，漏注册 Redis 改为抛出而非静默跳过（§9.7）；
> Contracts 的 `KickWatermark` 增加 `KeysFor` / `Latest`，SSO 与资源服务共用；
> SSO 侧 CORS 接线（白名单 + CorsPaths）评估后暂不做，跨域放行依赖网关，决策与重启条件见 §9.2；"其他服务拷贝接入"改为明确的拷贝包 + 宿主前提（§9.7）；
> §10.2 步骤编号、§10.4 列语义更正）
> 修订：2026-11-23（**移除"在线/离线"判定**：续期时间只是近似信号，据此硬判状态会把一直在用的用户标成离线，
> 还牵出阈值联动、运行时告警、`OnlyOnline` 开关一串补丁，得不偿失。删除 `OnlineUserDto.IsOnline`、
> `GetOnlineUsersDto.OnlyOnline`、DCC `OnlineUser:OnlineThresholdMinutes` 与阈值联动告警；列表 = 仍有存活会话的用户，
> 按最近续期倒序，会话上的 `LastRenewedAt` 保留作活跃度展示。见"列表语义"一节，§6 / §7 / §10 同步）
> 修订：2026-11-23（续，**移除列表的 `Channel`（Web / App）过滤**：列表是用户维度、没有"渠道"列，筛的东西页面上看不见，
> 选中后"会话数 / 最早登录 / 最近续期"还会按筛后的会话重算，行上却没有任何东西解释；"App"也只是"没有浏览器 sid 的
> token-only 登录"的推断，不特指手机 App。删除 `GetOnlineUsersDto.Channel` 与 `BuildOnlineUsersAsync` 的渠道下推；
> `UserSessionDto.Channel` 保留作展示 / 分组参考。见 §4）
> 修订：2026-11-24（**恢复单活 App 会话策略**，见 §1：token-only 新登录由服务端分配 `app:` 前缀的 sid，并删除同
> (SubjectId, ClientId) 上一次登录的整条续期链——谓词覆盖 `app:` 行与 sid 为空的存量行；经真实 IS4 管线测试确认
> 分配的 sid 会落到 refresh_token 行上。**注意**：同日工作区还有一批未入档的改动——登录世代 claim
> `masa_login_generation`、踢单个客户端的吊销标记、会话的 `DeviceSummary`、请求模型去掉 `GrantKey`、
> "踢全部"改写登录世代键而非 sub 水位线——本文 §2 / §4 / §9.4 / §10 中与这些相关的描述已过时，待另行修订）
> 前版方案（匿名 HTTP 端点 + Redis 消息 + kicked 标记）已被本文取代，旧内容见 git 历史。

---

## 1. 设计定稿（v2 grant-first）

**会话事实源 = `auth.PersistedGrant` 表**（IS4 EF operational store，运行时唯一 grant store；
Masa 的 `AddOidcCacheStorage` 注册的是 Masa 自己命名空间的同名接口，不参与 IS4 运行时）。
Keycloak userSession/clientSession 的 IS4 等价物：

- **clientSession** = 一条未过期、未消费的 `refresh_token` 行；
- **userSession**（浏览器维度）= 按 `SessionId` 分组；
- **门户会话** = SSO 自写的 `Type="sso_session"` 行（见 Type 注册表）；
- **user** = `SubjectId` 分组。

IS4 的两个免费特性支撑设计：① `RefreshTokenUsage=OneTimeOnly` 轮换续期——每次续期
INSERT 新行、旧行标 `ConsumedTime`，**已消费旧行的 `ConsumedTime` 即"最近续期时刻"，无需心跳**；
② 滑窗 `Expiration` + `EnableTokenCleanup`——过期行自动清理，列表查询过滤即可。

> 更正（2026-11-14 评审）：早期版本写的是"行 `CreationTime` 即最近活跃时刻"，**这是错的**。
> IS4 轮换时复用同一个 `RefreshToken` 对象、落库沿用原 `CreationTime`，因此同族所有行的
> `CreationTime` 恒等于登录时刻。活跃信号只能从 `ConsumedTime` 拿，详见下文"列表语义"。

### Type 注册表（约定，读这张表的新代码必须认识）

| Type | 写入方 | 说明 |
|---|---|---|
| `refresh_token` / `authorization_code` / `reference_token` / `user_consent` | IS4 协议端点 | IS4 往 `PersistedGrant` 写的四类（IS4 另有 `device_code` / `user_code` 两个类型常量，但设备流 code 存在独立的 `DeviceFlowCodes` 表，不进此表）。**只有 `refresh_token` 行代表可通知的客户端会话**；`user_consent` 不是会话，踢人不删 |
| `sso_session` | SSO `IdentityServerEventSink`（UserLoginSuccess 时 StoreAsync，天然按 Key upsert） | 门户会话行：Key=`sso-session:{sub}:{sid}`、ClientId 填行类型本身 `sso_session`（ClientId 列非空而门户行不对应真实客户端；不会与真实 ClientId 撞名；Admin 靠 Type 识别门户行，不读这一列；历史行里可能还是旧值 `sso-portal`，没有任何逻辑依赖它）、Expiration=30 天（取 `SsoCookieMaxLifetimeDays`，与 `LoginOptions.RememberMeLoginDuration`、水位线 TTL 同源；关闭浏览器未登出的行会留到 TTL 到期，期间列表里表现为"仍有存活会话"） |

常量统一在 `Masa.Auth.Contracts.Admin.Infrastructure.Constants.OnlineUserConsts`。

### 列表语义：有存活会话即列出，不判在线 / 离线

> 更正（2026-11-23）：早期版本带"在线 / 离线"状态（`IsOnline`）：会话最近续期时刻距今 ≤ 阈值（DCC
> `OnlineUser:OnlineThresholdMinutes`，默认 120 分钟 = 2 × IS4 默认 AT 寿命）为在线，并配套 `OnlyOnline` 开关、
> 阈值与客户端 AT 寿命的联动公式、运行时告警。**这套判定整体移除**：续期只在 AT 过期时才发生，"最近续期"
> 只是活跃度的近似信号（误差上界 ≈ AT 寿命；`ReUse` 客户端与纯门户行根本没有续期信号），据此硬判二元状态
> 会把一直在用的用户标成离线；要让它"差不多对"，又得靠阈值联动、告警和配置纪律去补，收益不抵成本。

现在的规则：用户名下只要有**存活会话**（组内存在 `ConsumedTime == null` 且未过期的行）就出现在列表里，
**按存活会话的最近续期倒序**（最近活跃者在前），不再返回在线 / 离线状态。每个会话上仍带 `LastRenewedAt`
（组内 `MAX(COALESCE(ConsumedTime, CreationTime))`），前端要展示活跃度就直接用它（标成"最近续期时间"，
别当"最近操作时间"）。refresh_token 与门户行的绝对寿命默认都是 30 天，所以列表语义是
"仍有有效登录态、可被踢的用户"，而不是"此刻正在操作的用户"。

App 会话（SessionId 为空的 token-only 流：password/phone_code/email_code/ldap/third_party；
`client_credentials` 不签发 refresh_token，不会出现在列表里）按 (subjectId, clientId) 组；Web 会话按 (sid, clientId) 组。

#### 为什么不是 `MAX(CreationTime)`（IS4 4.1.2 行为依据）

早期设计写的是"`RefreshTokenUsage=OneTimeOnly` 轮换续期 → 每次 INSERT 新行 → 行 `CreationTime` 即最近活跃时刻"，
**这个结论是错的**，源码链路（`DefaultRefreshTokenService` / `DefaultRefreshTokenStore` / `DefaultGrantStore`）：

1. 轮换时**复用同一个 `RefreshToken` 对象**：只写 `ConsumedTime`、改 `Lifetime`，然后清空 `ConsumedTime` 重新存储；
2. `StoreRefreshTokenAsync` → `CreateItemAsync(..., refreshToken.CreationTime, refreshToken.Lifetime)`——
   `CreationTime` 是从 `Data` 反序列化出来的**原值**。

因此**同一条续期链上所有行的 `CreationTime` 恒等于登录时刻**：`MAX(CreationTime)` 的语义是"最近一次登录"，
不是"最近活跃"。真实活跃信号在**已消费的旧行**上——每次轮换都给旧行写 `ConsumedTime = now`。

据此：
- **会话存活** = 组内存在 `ConsumedTime == null` 且未过期的行（整组都已消费说明续期链终结，不再展示）；
- **最近续期** = 组内 `MAX(COALESCE(ConsumedTime, CreationTime))`，**包含已消费行**；
- 从未续期的会话退化为 `CreationTime`（= 登录时刻），这是唯一可用的近似。

契约字段：`UserSessionDto.LoginTime`（组内 `MIN(CreationTime)`，同族恒定 = 登录时刻）与
`UserSessionDto.LastRenewedAt`（最近续期时刻）。二者在"一次登录 + 多次续期"的会话里**必然不同**。


### Redis 角色（收缩后）

| 键 | 状态 | 用途 |
|---|---|---|
| `online:users` / `online:sso-session:{sub}` | **移除** | 由 `sso_session` 表行取代（旧标记每用户单值、多浏览器覆盖） |
| `kicked:{sub}` | **改造** | → `online:kicked-at:sub:{sub}` / `online:kicked-at:sid:{sid}` 水位线（unix 毫秒，TTL 30 天，**命中不删键**） |
| `auth:kick-requests` | 新增 | Admin→SSO 踢人通知 Stream（consumer group `sso`，MAXLEN≈10000），仅传输 |
| `auth:kick-requests:dead` | 新增 | 投递超过 5 次仍失败的消息（死信，MAXLEN≈1000），需人工排查 |
| `online:kick-done:{entryId}:{目标序号}` | 新增 | 消费幂等标记，两段式：SETNX 抢 2 分钟处理租约（值 `processing`）→ 发送成功改写为 7 天已完成标记（值 `done`） |

### 单活 App 会话策略（token-only 登录清理同客户端旧 refresh_token）

**动机**：token-only 流（password / phone_code / email_code / local_phone / third_party_idp / ldap 等直连
/connect/token 的授权，无浏览器会话）每次完整登录都 INSERT 一条新 refresh_token 行，IS4 没有
"新登录顶替旧会话"机制；客户端若反复登录而不用 refresh_token 续期（实测 pinbar-app 单账号数日内堆积
~400 行），在线列表会按行展开成同 clientId 的海量"会话"。策略：**token-only 登录成功时删除同 (SubjectId, ClientId) 的旧
refresh_token 行，无条件生效、无配置开关**。

**实现**：挂在 SSO `CustomTokenRequestValidator`（IS4 每条 /connect/token 只注入这一个
`ICustomTokenRequestValidator`，扩展必须改本类，不能注册第二个）。IS4
`TokenRequestValidator.RunValidationAsync`（反编译 4.1.2 确认）先跑 grant 校验——password /
扩展 grant 在此完成用户验证并赋值 Subject——**之后**才调用本验证器，令牌签发（新行 INSERT）又在其后，
因此这里 subject 已知且不会误删本次新行。

**token-only 判定是语义的**（不维护 grant 名单）：判据 = 请求上的 `ValidatedRequest.SessionId` 为空
（IS4 只在 authorization_code / device_code 分支给浏览器 / 设备会话赋值，password / 扩展 grant / client_credentials
分支恒为空）。命中后本验证器先给本次登录分配服务端 sid `app:{guid}`（`OnlineUserConsts.AppSessionPrefix`，
与浏览器的 32 位十六进制 sid 分属不同命名空间，`IsAppSession(sid)` 识别），再做清理。IS4 4.1.2 的行为链
（扫描 IL 确认，并由 `Is4PipelineTests.Token_only_login_persists_the_assigned_app_session_id_on_the_refresh_token`
经真实管线锚定）：`DefaultTokenService.CreateAccessTokenAsync` 读取 `ValidatedRequest.SessionId` 写入 `sid` claim
（发生在本验证器**之后**，所以这里赋的值能被读到）→ `RefreshToken.SessionId` → `DefaultRefreshTokenStore` →
`PersistedGrant.SessionId`，令牌里的 `sid` 与落库行同值。以后新增扩展授权验证器无需维护名单，自动纳入单活语义。
除上述判据外再叠加"**本次请求确实会签发 refresh_token**"——即请求申请了 `offline_access`
（`ValidatedRequest.ValidatedResources.Resources.OfflineAccess`，scope 校验阶段赋值、先于本验证器；取不到按未申请处理）——
与 subjectId 非空。**不能用 `Client.AllowOfflineAccess`**：那只是客户端"被允许"（新建客户端默认 true），
一次只申请 `openid profile` 的登录不产生新的 refresh_token 行，若照样清理，会在没有任何替代会话的情况下
杀掉用户在另一台设备上的会话（2026-11-14 评审修正）。
"App 登录"按语义判定，**包括域身份断言（jwt-bearer）等带 subject 的扩展授权**：这类客户端若靠 refresh_token 长期续期，
同样会被下一次登录顶掉。

**删除谓词**（`RefreshTokenGrantFilters.StaleAppSessions`，`ExecuteDeleteAsync`，与踢人同模式）：
`Type == refresh_token && (SessionId IS NULL OR SessionId LIKE 'app:%')`。`app:` 是新登录；**null 是分配 sid 之前的
历史 App 登录**（已部署版本里 App 行的 SessionId 全是 null，线上堆积的就是这一类），同 (sub, client) 下次登录时一并清掉。
`refresh_token` 类型里 sid 为空的只可能是 App 登录，所以包含 null 没有副作用。Web（code 流）会话与 `sso_session` 门户行不受影响。

**显式排除（`SingleActiveAppSessionPolicyTests` 锚定相关常量字面量防漂移）**：

- `refresh_token`：轮换续期而非新登录，不显式排除会在每次刷新时把正在续期的会话杀死；
- `authorization_code`：浏览器 code 流，`ValidatedRequest.SessionId` 非空，本就不命中判据；
- `device_code`：设备流，本 SSO 未启用，显式排除以防误清；
- token-exchange（管理员模拟登录，`MasaGrantType.TOKEN_EXCHANGE`；旧的 `impersonation` 扩展授权已在 #1499 改造）：
  不能杀被模拟者的真实会话。

**边界**：

- 被顶掉的旧设备：未过期的 access_token 仍可用到过期（不写水位线、不发通知），下次 refresh 得 `invalid_grant`
  （标准 OIDC 行为，与踢人后语义一致）；
- 存量堆积行无需一次性清理：同 (sub, client) 下次登录即全删；不再登录的用户最迟按
  refresh_token 过期 + TokenCleanup 自然消失；
- 两个并发登录可能各留一行（≤2 行），下次登录收敛，不加锁；
- 清理失败仅记 Warning 不阻断登录（最坏退化为旧行堆积，下次登录重试）；
- 判定依赖 IS4 内部行为链（4.1.2 反编译逐环确认），升级 IS4 时需复核该链仍成立。

**冒烟**：同账号连续登录两次 → 列表只剩 1 条 App 行且旧行 refresh 返回 `invalid_grant`；
换客户端登录互不影响；浏览器多窗口登录不受策略影响。

> **更正（2026-11-14）：此前的实现从未生效。** 旧代码写的是 `Set<PersistedGrant>().Where(...).ExecuteDeleteAsync()`。
> Masa 的 `OpenIdConnect.Domain` 包在**全局命名空间**里有一个同名的 `PersistedGrant` 实体（只映射在 Admin 的
> `AuthDbContext`），而命名空间内的类型优先于 `using` 导入，所以 SSO 里裸写 `PersistedGrant` 绑到的是它，
> 不是 IS4 EF 的 `IdentityServer4.EntityFramework.Entities.PersistedGrant`。SSO 的 `PersistedGrantDbContext` 模型里没有这个类型：
> 编译通过，运行时抛 `Cannot create a DbSet for 'PersistedGrant' because this type is not included in the model ...`
> （已用真实 `PersistedGrantDbContext` 复现），被 `catch` 记成 Warning
> （`Single-active App session policy: failed to revoke stale refresh_token grants ...`）后吞掉，登录照常成功，
> 所以表现为"旧行一直堆积"而不是报错。
>
> 现已改为经 `RefreshTokenGrantFilters.StaleAppSessions`（`Infrastructure/OnlineUser/`，用别名固定 IS4 EF 实体）
> 查询，并由 `CustomTokenRequestValidatorGrantCleanupTests` 对真实 IS4 `PersistedGrantDbContext`（SQLite）执行覆盖
> ——再绑错类型，删除不会发生，断言立刻失败。
>
> **影响范围**：单活策略连同本分支的其余改动都还没提交（`HEAD` 里的 `CustomTokenRequestValidator` 没有这段逻辑），
> 所以**没有已发布版本受影响，也没有"升级行为变化"**；受影响的只是用本分支工作区构建做过联调的环境——
> 那里"登录后旧行没被清掉"的现象就是这个 bug，此前基于该构建得出的单活策略联调结论作废，须重新冒烟（见上）。
> 排查线索：旧构建日志里持续出现上述 Warning；修复后同一位置变为 Information 级的
> `revoked N stale refresh_token grant(s)`。
>
> 策略本身的既定语义不变，上线前仍需与 App 侧确认可接受：同一账号在**同一 App 客户端**上多设备并行登录会变成
> "后登录者顶掉先登录者"（被顶的设备下次 refresh 得 `invalid_grant`）。

### refresh 时修剪已消费行（与单活策略互补）

**问题**：`RefreshTokenUsage=OneTimeOnly` 下，每次 refresh 都**新插入**一行 `refresh_token`，旧行只被标记 `ConsumedTime`、
**不删除**，一直留到 `Expiration`；IS4 自带的 `TokenCleanup` 只删已过期行。一个活跃会话的行数 = 它的 refresh 次数，
AT 越短增长越快（估算：AT 1 小时约 24 行/天，AT 15 分钟约 96 行/天，30 天可达数千行；每行 `Data` 里还有序列化的令牌声明，通常 1KB 以上）。
影响的是用户列表：`BuildOnlineUsersAsync` 对列表内用户名下**所有**行（含已消费历史）读入内存分组，开销随历史行线性增长。
**清理不影响踢人本身的正确性**，它是为了让"缩短 App 的 AT"不把表和列表接口拖垮。

**与单活策略的分工**（触发时机不同，互不覆盖）：

| | 单活 App 会话（`StaleAppSessions`） | refresh 修剪（`ConsumedInChain`） |
|---|---|---|
| 触发 | **新登录**（password 等；`refresh_token` 请求直接跳过） | **`refresh_token` 请求**（仅 `RefreshTokenUsage=OneTimeOnly` 的客户端） |
| 删除范围 | 同 (SubjectId, ClientId)、`SessionId IS NULL`（存量）或以 `app:` 开头的**全部**旧行（存活 + 已消费） | 同一续期链 (SubjectId, ClientId, SessionId) 上 `ConsumedTime != null` 的行 |
| 作用 | 顶号：连根清掉上一次登录的整条链 | 同一次登录内修剪历史：链上只留最新的 |
| 覆盖不到的 | Web 链（浏览器 sid，不属单活范围） | — |

**实现**：同在 `CustomTokenRequestValidator`（`PruneConsumedRefreshTokensAsync`，`ExecuteDeleteAsync`，不新增 `BackgroundService`，
没有多实例并发问题）；谓词在 `RefreshTokenGrantFilters.ConsumedInChain`。反编译 IS4 4.1.2 确认的时序：
`ValidateRefreshTokenRequestAsync` 已赋值 `ValidatedRequest.RefreshToken` / `Subject`，**之后**才调用自定义验证器；
"当前行标记已消费 + 插入新行"发生在更后面的令牌签发（`DefaultRefreshTokenService.UpdateRefreshTokenAsync`）。
所以此刻当前行仍存活、库里已消费的全是更早的历史，全部删掉即可——**本次轮换结束后链上只剩"新插入的存活行 +
刚被标记已消费的当前行"，稳态每条链 2 行**，列表展示的"最近续期时刻"（已消费行的 `ConsumedTime`）不丢。

- 链键取自 refresh token 本身（`RefreshToken.SubjectId / ClientId / SessionId`，即落库行的同名列），不取请求上的 `SessionId`（refresh 请求的该值恒为空）；
- `SessionId` 为空（App 链）按 `IS NULL` 精确匹配，不是"不过滤"——Web 链的修剪不会波及同用户同客户端的 App 链，反之亦然；
- 失败只记 Warning（`Failed to prune consumed refresh_token rows ...`），不阻断刷新；最坏是旧行多留一轮，下次 refresh 再清。
  若删除后令牌签发失败，该会话的"最近续期"暂时退化为登录时刻，下次成功 refresh 即恢复；
- 存量历史行：每条链在下次 refresh 时一次性清掉；不再 refresh 的会话最迟随 `Expiration` 被 `TokenCleanup` 删除；
- **安全性不变**：IS4 4.1.2 没有 refresh token 重用检测（`AcceptConsumedTokenAsync` 默认拒绝，仓库内无自定义 `IRefreshTokenService`），
  已消费的旧 token 被重放时，无论是"已消费"还是"不存在"，结果都是 `invalid_grant`。**依赖 IS4 内部行为链，升级 IS4 时需复核**：
  ① 自定义验证器调用时 `RefreshToken` 已赋值；② 当前行在签发阶段才被标记已消费；③ 无重用检测。

## 2. 踢人链路（Admin 编排，四级粒度）

请求模型 `KickOnlineUserModel(SubjectId, SessionId?, ClientId?, AllSessions=false)`：

| 组合 | 含义 | 水位线 |
|---|---|---|
| App `SessionId` | 单次 App 登录，覆盖其整条续期链 | 写 App sid 撤销标记 |
| `SessionId + ClientId` | 浏览器会话中的单个客户端 | 写客户端级撤销标记，不拒绝门户 Cookie |
| `SessionId` | 整个浏览器会话 | 被删行涉及的 sid |
| `AllSessions=true` 且无其他目标 | 该用户**全部会话**（**不含 `user_consent`**） | 更换用户登录版本 |
| 仅 `ClientId` | **非法**，返回 400（过滤层兜底为"匹配 0 行"，绝不退化为全踢） | — |
| 未指定目标，或全踢同时携带单会话目标 | **非法**，返回 400 | — |

`user_consent` 在**所有分支**都被排除（不只是"全部"分支）：踢人只终止会话，不撤销用户的授权同意。
`FilterForKick` 把 `Type != user_consent` 提到最外层的公共谓词上，新增分支自动继承。

3. **写水位线**（同步，不依赖 SSO 在线）：SSO 的 `OnValidatePrincipal` 比较 Cookie `IssuedUtc`
   与水位线（sid / sub 一次 MGET 取回后逐个比对），早于水位线即拒绝——**不删键**，被踢后重新登录（IssuedUtc 更晚）自然通过。
（`IssuedUtc` 随 Cookie 滑动续期更新，但校验发生在续期之前，所以判定成立。）
Cookie 缺 `IssuedUtc`（正常不会出现）按"最早"处理：存在水位线即拒绝（fail-closed）。
   钩子由 `AddSsoKickWatermark()` 注册（`SsoKickWatermarkExtensions`）：必须在 `PostConfigure` 里追加
   并保留原有 `OnValidatePrincipal`，否则会覆盖 IS4 对门户 Cookie 的配置。

1. **鉴权**：方法上的 `[MasaAuthorize]` 校验 `api.online-user.kick`（与 TeamAdd 同一套机制），未授权返回 **403**（见第 3 节）。
2. **快照**：先按过滤条件查出将被删的行（用于 sid 水位线、通知目标）。
   **步骤顺序是刻意的：快照 → 水位线 → Stream → 最后删行。** DB 与 Redis 无法同事务，靠顺序换可重试性：
   Redis 两步都是幂等的，失败发生在删行之前时 DB 毫无变化，管理员重试即可完整重做；若先删行，
   Redis 一旦失败，行已删、重试时快照为空，sid 水位线与 backchannel 目标就永久丢了（`OnlineUserKickFlowTests` 覆盖）。
   删行失败（极少见）则 Redis 侧已生效，重试会补删并重发通知（客户端处理重复 logout_token 天然幂等）。
3. **写水位线**（同步，不依赖 SSO 在线）：SSO 的 `OnValidatePrincipal` 比较 Cookie `IssuedUtc`
   与水位线（先 sid 后 sub），早于水位线即拒绝——**不删键**，被踢后重新登录（IssuedUtc 更晚）自然通过。
   （`IssuedUtc` 随 Cookie 滑动续期更新，但校验发生在续期之前，所以判定成立。）
   Cookie 缺 `IssuedUtc`（正常不会出现）按"最早"处理：存在水位线即拒绝（fail-closed）。
4. **XADD `auth:kick-requests`**：消息 `KickRequestMessage(SubjectId, Targets, OperatorId, KickedAtUtc)`，
   `Targets` 按被删 `refresh_token` 行的 sid 拆分：每个浏览器会话一个 `KickTarget(sid, clientIds)`，
   无 sid 的 App 登录合为一个 `sid=null` 目标。仅在存在目标时发送。
5. **删行**：按**同一过滤条件** `ExecuteDeleteAsync`
   （不按快照主键删——否则快照后并发 refresh 新写入的行会残留一条有效 token）。
6. **SSO `KickRequestConsumer`**（异步，与上面解耦）：XREADGROUP → 逐目标调用 `IBackChannelLogoutService`（带 sid，
   满足 `BackChannelLogoutSessionRequired` 客户端）→ XACK。
   - 幂等粒度为 消息×目标，**两段式**：先 `SETNX` 一个 2 分钟的处理租约，发送成功再改写为 7 天的已完成标记，发送失败释放租约。
     进程在"抢到标记→发送完成"之间崩溃时租约自行过期，消息被 `XAUTOCLAIM` 重新认领后可重发（直接写 7 天标记会让这个窗口里的
     通知永久丢失）；租约被他人持有的目标本轮不处理、整条消息不 ACK（不能当成已完成）。租约 TTL 必须小于认领空闲阈值
     （5 分钟），`KickRequestConsumerTests` 锚定该约束；
   - 单条失败不 ACK、不影响同批其他消息；
   - 消费组的创建与 `NOGROUP` 后的重建都在循环内、由统一的错误兜底重试：BackgroundService 里逃出 `ExecuteAsync` 的异常默认会
     让宿主停机，SSO 是登录入口，不能被踢人通知这条旁路的 Redis 抖动带走；
   - `XAUTOCLAIM` 每 5 分钟认领 pending（含宕机实例遗留），超过 5 次投递转死信并 ACK；
     **Redis < 6.2 没有 XAUTOCLAIM 时自动降级为 `XPENDING` + `XCLAIM`**（5.0+；客户端侧按空闲时长筛选，
     因为 XPENDING 的 IDLE 选项同样要 6.2+），已在 Redis 5.0.14 / 6.2.18 实测；
   - 消费组首次创建从 `0-0` 起，SSO 首次启动前已写入的通知也会补发；
   - 每条消息开独立 DI scope 取 `IBackChannelLogoutService`（依赖链含 Scoped 的 `IMasaStackConfig`）。
7. **审计**：`OperationTypes.SignOut` + 描述（操作者/被踢者/粒度/行数/客户端），失败不阻断踢人。
8. 已删除：匿名 SSO 端点 `LogoutUserAsync` / `IsInternalNetwork`、`kicked:{sub}` 键。
   Admin 的 `SsoAddr` HttpClient 已随 Swagger 的 ROPC 登录（`LoginByAccountAsync`）一并移除：Swagger 改用框架自带的 Authorize 弹窗，手动粘贴 SSO 签发的 access_token。

### IS4 backchannel 的真实约束（反编译 IdentityServer4 4.1.2 确认）

- `DefaultBackChannelLogoutService.CreateTokenAsync` 用的 `IssueJwtAsync(lifetime, claims)` 依赖
  `HttpContext` 推导 issuer——**在 BackgroundService 里会抛 `ArgumentNullException`**。
  → `KickBackChannelLogoutService` 继承默认实现，无 HttpContext 时改走三参重载
  `IssueJwtAsync(lifetime, issuer, claims)`；issuer 取 `IdentityServerOptions.IssuerUri`，
  未配置则取 `IMasaStackConfig.GetSsoDomain()`（与 Admin 校验令牌的 Authority 同源）。
  有 HttpContext 的请求内场景行为不变。
- 客户端 `BackChannelLogoutSessionRequired`（默认 true）且通知没有 sid 时，IS4 抛
  `ArgumentException("Client requires SessionId")`。→ 按 sid 扇出；仍无 sid 的 App 目标上，
  要求 sid 的客户端被跳过并告警（App 会话没有浏览器 sid，不存在 sid 可发）。
- IS4 的 backchannel HTTP 客户端**吞掉对客户端的 HTTP 失败**（只记日志、不抛），所以"客户端不可达"
  **不会重试**；消费者重试只覆盖 SSO 自身/Redis 故障/令牌签发失败。
- backchannel 的目标客户端集合 = 被删 `refresh_token` 行的 ClientId ∩ 配置了 `BackChannelLogoutUri` 的客户端。
  只有 `authorization_code`/`reference_token` 而无 refresh_token 的客户端不会收到通知
  （其 token 已随行删除失效，只是少了近实时的客户端登出）。

踢人后：App 下次 refresh → `invalid_grant`；登记了 `BackChannelLogoutUri` 且有服务端宿主的 Web 客户端收 backchannel
logout_token（近实时；纯前端 SPA 没有可接收 POST 的宿主，靠 §9.2 的 /session/status 探测心跳发现被踢）；SSO 门户 Cookie 下次请求被拒；
经 IS4 校验的令牌路径（userinfo / introspection / token-exchange 的 actor_token）按水位线拒绝（§9.1）；
资源服务本地验 JWT 时 AT 过期前仍可调 API——**App 的收敛时间 = 剩余 AT 寿命（+ 资源侧 JwtBearer 默认 5 分钟
时钟偏差）**，平均约为一半。这个窗口的大小由客户端 `AccessTokenLifetime` 决定（IS4 与 Masa 实体默认 3600s，
即最坏约 65 分钟；缩到 900s 后最坏约 20 分钟），配置方法与边界见 §7；个别客户端可启用 `AccessTokenType=Reference`
获得删除即 401，代价是资源侧 introspection。

## 3. 端点与权限

- `GET api/online-user/GetList` / `GET api/online-user/{subjectId}/sessions` / `POST api/online-user/kick`
- **鉴权靠处理方法上的特性，不靠 `RouteHandlerBuilder`**：Masa 的 `ServiceBase.RouteHandlerBuilder` 只在
  `AutoMapRoute` 里被读取，而 `Program.cs` 开了 `DisableAutoMapRoute`，显式的 `MapGet/MapPost` 不会应用它
  （实测：endpoint 元数据里没有任何授权信息，等于匿名可访问；全局也没有 `FallbackPolicy` 兜底）。
  所以构造函数里不再写 `RouteHandlerBuilder = ...RequireAuthorization()`（它没有作用，反而造成"已受保护"的错觉）。
  - 两个查询接口：`[Authorize]`——只校验登录（未登录 401），与现有列表接口的口径一致，不需要权限码
    （曾设计过 `api.online-user.list`，已去掉）。
  - 踢人接口：`[MasaAuthorize]`（**不写 Code**）——与 `TeamService.CreateAsync`（TeamAdd）同一套机制，已实测
    方法上的 `[MasaAuthorize]` 会进 endpoint 元数据（早先"不进元数据"的判断是错的）。
    判定过程：`CodeAuthorizationMiddlewareResultHandler` 按请求路径推导权限码 `{serviceId}.api.online-user.kick`，
    与用户的 Api 权限（`ReplenishCode = {AppId}.{Code}`，经 `WildCardContains` 通配匹配）比对，未命中 403。
    **不要显式写 Code**：显式 Code 不会被加 `{appId}.` 前缀，而用户权限码带前缀，会永远匹配不上。
  - 因此种子权限 Code 必须与"路径推导结果"一致；改路由必须同步改 `ElementPermissionCodes.ApiOnlineUserKick`
    （`OnlineUserAuthorizationTests` 固定这条约束）。
- 与 TeamAdd 一致意味着：内置 admin 账号自动拥有全部权限（无需绑角色）；权限码匹配支持通配符 `*` / `?`；
  用户权限码列表有 5 秒滑动缓存（权限变更最多约 5 秒后生效）。
  （注意：`WildCardContains` 是未锚定的子串匹配，这是 `[MasaAuthorize]` 机制本身的特性，对所有接口一视同仁。）
- 种子：`AuthSeedData` 的 `#region Auth` 里与 `teamAddApi` 同写法定义 Api 权限 `api.online-user.kick`
  （`onlineUserKickApi`），加入 `authMenus` 一并种子。注意三点：
  - 与其余 Auth 权限共用同一个 `!Any(SystemId == Auth)` 守卫：**只有全新初始化的库会种上，已初始化过的存量库不会补种**。
    内置 admin 的权限来自"全部权限缓存"，权限行不在库里时 admin 调踢人接口也是 403，存量库需另行补这条权限行。
  - 它是裸 Api 权限，没有像 TeamAdd 那样挂 Element 并 `BindApiPermission`。普通角色拿 Api 权限的路径是 Element 的关联
    （见 `GroupPermissionsByUserAsync`），所以目前只有内置 admin 能放行；要放行普通角色，需补一个 Element 权限并绑定。
    （角色管理 UI 在本仓库之外，裸 Api 权限能否直接绑给角色未确认。）
  （若某环境在去掉 list 权限之前已启动过 Admin，库里会残留一条 `api.online-user.list` 权限行，
  无任何代码引用，可在角色管理里手动删除，不删也无害。）

## 4. API 契约变更（破坏性，调用方在本仓库之外）

Admin 前端已在 #1467 中移出本仓库，以下变更需通知消费方：

- `OnlineUserDto` / `UserSessionDto` 为新的分组结构（按用户 → 会话；`Channel`、`GrantKey`）；
- `UserSessionDto.LastActiveAt` → **`LastRenewedAt`**（语义修正：最近一次 refresh_token 轮换时刻，
  不是"最近操作时刻"，误差上界约等于客户端 `AccessTokenLifetime`）。`LoginTime` 保留但语义澄清为
  "本次登录时刻，同族恒定"。前端字段名需要同步改。
- **2026-11-23 移除"在线 / 离线"判定**：`OnlineUserDto.IsOnline` 字段删除（响应 JSON 不再有 `isOnline`），
  列表入参 `OnlyOnline` 删除（请求里再带也会被忽略）。列表语义变为"仍有存活会话的用户"，按最近续期倒序。
  **前端须同步：去掉"状态"列 / 在线离线筛选，不再传 `OnlyOnline`**（MFE 已于同日改完，见 §10.5）；要展示活跃度就用会话的 `LastRenewedAt`。
  发布顺序：前端先发或与后端同发——新前端对旧后端仍可用（列表只是仍按旧默认只返回近期续期的用户）；
  旧前端对新后端读不到 `isOnline`，会按默认值 `false` 把所有用户显示成"离线"。
  行为变更：此前默认 `OnlyOnline=true` 只返回近期续期的用户，移除后**所有有存活会话的用户**（含 30 天内登录过、
  早已不活跃的）都会返回，等同于此前传 `OnlyOnline=false` 的结果。（`OnlyOnline` 本身是 2026-11-14 才加的，
  更早之前的列表就是这个口径。）
- 踢人请求 `KickUserModel` → `KickOnlineUserModel(SubjectId, SessionId?, ClientId?, GrantKey?)`；
  **单独的 `ClientId` 现在返回 400**；**`GrantKey + SessionId` 同时出现也返回 400**；
- 踢人响应 `KickOnlineUserResultDto(RemovedGrants, ClientIds)`：`RemovedGrants` 是**删除的 grant 行数**
  （含已消费的轮换旧行与 `authorization_code` 等非会话行），不含 `user_consent`，不等于会话数；
  为 0 不代表失败（水位线与通知仍已生效）。
- **2026-11-23 移除列表的 `Channel` 过滤**：`GetOnlineUsersDto.Channel` 删除（请求里再带也会被忽略，不报错）。
  列表是用户维度、没有"渠道"列，选中某渠道后用户行与"会话数 / 最早登录 / 最近续期"都按筛后的会话重算，页面上却看不出原因
  （它的语义此前还改过一次：从"筛用户但仍带全部会话"改成"按会话行过滤"，都易被误读）；"App"也只是"没有浏览器 sid 的
  token-only 登录"的推断，不特指手机 App。`UserSessionDto.Channel` 保留（由 `SessionId` 是否为空推出、不落库，仅作展示 / 分组参考），
  `GET {subjectId}/sessions` 仍返回全部会话。
  **前端须同步：去掉渠道下拉，不再传 `Channel`**（MFE 已改，见 §10.5）。旧前端对新后端：下拉仍在，但选了不再生效，列表始终返回全部渠道。

## 5. 验证状态

自动化（全绿）：

- `Masa.Auth.EntityFrameworkCore.Tests`：IS4 store 写/读/删 `sso_session` 自定义 Type、按 Subject 全删、
  按 sid 删、TokenCleanup 按 Expiration 清理不分 Type（IS4 store 自身语义；Admin 踢全部另行保留 consent）。
- `Masa.Auth.Service.Admin.Tests`（`OnlineUserSessionTests` / `OnlineUserAuthorizationTests`）：
  会话分组/渠道；**活跃时间语义**（同族 `CreationTime` 相同、仅 `ConsumedTime` 递增的真实 IS4 形态；
  长会话的最近续期取已消费行的 `ConsumedTime`；整组已消费不展示；从未续期退化为登录时刻；
  闲置用户照常列出、只按最近续期排序，没有在线阈值）；
  四级踢人过滤与 SubjectId 隔离；**所有分支都保留 `user_consent`**；
  仅 ClientId 不匹配任何行；`GrantKey + SessionId` 被拒；`ExecuteDeleteAsync` 实际删除结果；`ValidateKick`；水位线 sid 集合；
  backchannel 目标按 sid 拆分；鉴权约束（三个接口的授权特性都在、踢人的 `[MasaAuthorize]` 不带
  Code/Roles、种子权限码与路由推导结果经真实匹配器对得上）。权限放行/403 的运行时行为由框架执行，
  这里不重复测，发布前需手工验证（见下）。
- `OnlineUserKickFlowTests`：`KickUserAsync` 的步骤顺序（Redis 写入时行仍在、删行最后）；
  Redis 在水位线/Stream 任一步失败时 DB 毫无变化，重试能重建 sid 水位线与通知目标。
- `Masa.Auth.EntityFrameworkCore.Tests` 的 `CustomTokenRequestValidatorGrantCleanupTests`（共 16 个用例，theory 行计入，其中 5 个是下面单列的 sid 回填用例；该测试项目为此引用了
  `Masa.Auth.Web.Sso`）：用**真实的 `CustomTokenRequestValidator` + 真实 IS4 `PersistedGrantDbContext`（SQLite 内存库）**
  执行两处清理——
  - refresh 修剪：只删目标链上的已消费行、存活行保留；不动其他 Type（`user_consent` / `authorization_code` / `sso_session`）、
    其他用户 / 客户端；Web 链按 sid 精确匹配且不波及 `SessionId` 为空的 App 链；`ReUse` 客户端不修剪；
    模拟一次完整轮换后链上只剩 2 行且已消费行的 `ConsumedTime` 保留；
  - 单活 App 会话：password 登录清掉同 (sub, client) 的 App 链整条（存活 + 已消费），Web 链 / 其他客户端 / 其他用户 / 其他 Type 不动；
    `impersonation`、本次请求没申请 `offline_access`（含"客户端允许但请求没带该 scope"与 scope 校验结果缺失两种）、
    带 sid 的 `authorization_code` 几种情形不删任何行；
  - 数据库不可用时两处清理都吞掉异常，不阻断登录 / 刷新。
  这组测试用变异验证过（去掉 `ConsumedTime` 条件、把 `SessionId IS NULL` 当"不过滤"、单活谓词去掉 `SessionId IS NULL`
  各自都会让测试失败），并锚定 §1 的实体类型绑错问题。
- 同一测试类里的 **refresh 回填 `sid`** 用例（`BackfillSessionIdOnRefresh`，不碰库、直接断言请求对象）：Web 链 refresh 后
  `ValidatedRequest.SessionId` 取自 refresh token 的 `SessionId`；App 链（refresh token 无 sid）保持为空；非 refresh 授权类型
  （password / token-exchange，特意挂一个带 sid 的 refresh token，让授权类型守卫成为唯一屏障）不回填；请求上已有的 `SessionId` 不被覆盖。
- `Masa.Auth.Web.Sso.Tests`（`KickWatermarkTests` + `Is4PipelineTests` 的踢人段；内存 IS4 宿主 + 水位线桩，不连 Redis）：
  共用判定（Contracts 的 `KickWatermark`，SSO 与资源服务同一份）：`IsKicked` 按 `auth_time`（秒）与水位线比较（同一秒按未被踢、缺 `auth_time` fail-open）、
  `KeysFor` 的键顺序与格式（键格式是线上协议，测试里写死字面量）、`Latest` 取最晚且忽略缺失 / 无法解析的值；`IsActiveAsync` 只在 `AccessTokenValidation` 时查水位线、
  Redis 异常 fail-open；经真实 `ITokenValidator` 的链路——踢前签发的 AT 得 `invalid_token`、踢后重登的 AT 通过、他人被踢不受影响、
  被踢管理员的 `actor_token` 不能再发起模拟；token-exchange 签出的令牌带 `auth_time`，且被模拟用户被踢后失效；
  经真实 `IUserInfoRequestValidator`（`/connect/userinfo` 的同一条链）——被踢会话的令牌判 `invalid_token`
  （踢后重登的令牌通过，由上面经 `ITokenValidator` 的用例覆盖，两条路径走同一个钩子）；
  `GET /session/status` 探测心跳的 200 / 400 语义与 `no-store`、Bearer 头解析、路由字面量 `/session/status`（跨仓库契约，§9.2）；**过期 AT 的错误码 `expired_token` 有测试锚定**
  （手工签名 `exp` 在 1 小时前的令牌——IS4 的 ClockSkew 默认 5 分钟，真实等待过期不可行）；
  `ClientUserSession` 无会话时不抛异常、不碰缓存。
- `KickWatermarkValidatorTests`（Admin.Tests，12 用例）：资源侧"每请求校验"（§9.7）的判定与接线——
  claims 读取（缺 `auth_time` 按null 非 0，防误判）、MGET 键拼接、sid/sub 取较晚者、fail-open（缺 claim 不碰 Redis、
  Redis 异常不抛、读取永不返回时在 300ms 上限内放行）、真实注册路径的 `OnTokenValidated` 接线（命中 Fail / 重登与缺 claim 放行 /
  宿主漏注册 Redis 时抛出而不是静默跳过）。变异验证过（跳过判定失败 3 例；去掉 300ms 上限、把"抛出"改回"静默跳过"各自让对应用例失败）。
- `KickRequestConsumerTests`（同一测试项目，用内存 Redis 桩，不连真实 Redis）：两段式租约（发送瞬间标记是短 TTL 租约、
  成功后为 7 天完成标记）、崩溃后租约过期可补发且不重复、租约被他人持有时不 ACK、发送失败释放租约、释放失败不盖掉原始异常、
  毒消息被 ACK、消费组创建 / 重建失败不让 `ExecuteAsync` 退出。变异验证过（把租约改回 7 天标记、把"推迟"当成已完成、
  把建组放回循环外 / catch 块内各自都会让测试失败）。
- `MixedBearerAuthenticationTests`：形状分流，**并对着 IS4 真实的 `DefaultHandleGenerationService` 生成 500 个句柄**确认全部被识别为句柄。
- 未覆盖：SSO 侧的 `KickBackChannelLogoutService`、`SsoKickWatermark` 的 Cookie 校验与 `RedisKickWatermarkReader` 的
  真实 Redis 读取（依赖 Redis 与 IS4 运行时），靠下面的手工冒烟。

**发布前手工冒烟（需运行环境，尚未执行）：**

1. 踢人删行后立即 refresh → 必须 `invalid_grant`（运行时最终确认 grant store 唯一）。
2. Chrome + Safari + ROPC 登录同一账号 → 列表 1 用户、Web 按 sid 分组、App 按行展开。
3. 踢单条 App grant / 整浏览器 / 全部的实际效果。整浏览器要特别确认：被踢浏览器的下一次请求被拒并要求重新登录，
   同账号的另一个浏览器不受影响（sid 水位线读的是 Cookie 票据 `Properties.Items["session_id"]`，不是 `sid` claim）。
4. **backchannel 真实送达**：准备一个配置了 `BackChannelLogoutUri` 的 Web 客户端，踢人后确认该地址
   收到 `logout_token`，且 `iss` 与 SSO 对外地址一致、含 `sid`（这是 BackgroundService 无 HttpContext 路径的首次真实验证）。
5. 踢后立即重新登录成功；多浏览器旧 Cookie 持续被拒（水位线不删键）。
6. 踢全部后用户的 consent 仍在（再次授权不弹同意页）。
7. SSO 宕机时踢人 → 行与水位线已生效，恢复后补发 backchannel；重复投递不重复通知。
8. 鉴权（框架执行，单元测试覆盖不到，必须实测）：
   - 未登录（无 token）调用三个接口均返回 **401**（重构前两个查询接口实际是匿名可访问的）；
   - 内置 admin 账号踢人放行（全新初始化的库；存量库需先补权限行，见 §3 种子说明）；无 `api.online-user.kick` 权限的账号返回 **403**；
   - 403 时 Admin 日志会打印 `authentication failed code ...`，核对它等于 `{serviceId}.api.online-user.kick`；
   - 列表 / 会话接口登录即可访问（不需要权限码）。
9. `GET/POST /LogoutUserAsync` 均返回 404。
10. **Reference 客户端踢人即时失效（introspection 链路）**：配置 `IdentityServer:IntrospectionClientId/Secret`（DCC）并
    将测试客户端设为 `AccessTokenType=Reference` 后：用该客户端的 opaque 令牌调 Admin API 正常 200；踢人（删行）后
    **同一令牌的下一次请求立即 401**（默认无缓存）；`IntrospectionCacheSeconds>0` 时 401 在缓存到期内出现。
11. **JWT 客户端不受接线改造影响**：未切 Reference 的客户端（JWT 令牌）调 Admin API 行为与改造前完全一致
    （含证书豁免、claims 映射、`[MasaAuthorize]` 403 判定）；introspection 密钥未配置时 Admin 启动无异常。
12. **claims 对齐**（introspection 响应 vs JWT 本地解析）：同一用户分别用 JWT 与 opaque 令牌调
    `GET /api/online-user/GetList`，确认 `IUserContext` 的 UserId/Account/StaffId 一致、`[MasaAuthorize]` 权限判定一致。
10. **App 踢人在 AT 寿命内收敛**（需先按 §7 把 App 客户端 AT 缩短并 `SyncOidc`）：App 登录后拿到 AT，Admin 踢该 App 会话，
    记录时间；AT 仍可调 API 直到过期；AT 过期后 refresh 必须得 `invalid_grant`。最迟收敛时间应 ≤ AT 寿命 + 5 分钟。
11. **refresh 修剪**：同一 App 会话连续 refresh 5 次以上，每次后查 `auth.PersistedGrant`（`Type='refresh_token'`、该 sub+client、
    该会话的 `SessionId`——新登录为 `app:` 前缀，上线前的存量行为 NULL）→ 稳态只剩 **2 行**（1 存活 + 1 刚消费）；
    列表里该会话仍在、`LastRenewedAt` 随每次 refresh 前进；
    同账号的另一个客户端 / 浏览器会话的行数不变；踢人后 refresh 仍得 `invalid_grant`。
12. **单活 App 会话**：同账号同 App 客户端连续两次 password 登录（scope 含 `offline_access`）→ 旧 refresh_token 行已被删、
    旧设备 refresh 得 `invalid_grant`、列表只剩 1 条 App 行；新行的 `SessionId` 为 `app:` 前缀；SSO 日志出现
    `Single-active App session policy: revoked N stale refresh_token grant(s) ...` 而不是 Warning。
    **存量行**：升级前该账号堆积的 `SessionId IS NULL` 行，应在升级后的第一次登录时被一并清掉（日志里的 N 等于旧行总数）。
13. **协议端点的跨域（CORS）**：从 SPA 所在源对 `/session/status`（及 `/connect/userinfo`）发预检 `OPTIONS`（`Access-Control-Request-Headers: authorization`），
    响应必须带 `Access-Control-Allow-Origin`（等于 SPA 源）、`Access-Control-Allow-Headers` 含 `authorization`；随后带 AT 的 `GET` 返回 200
    且同样带 CORS 头。**SSO 自身在 Release 下不发任何 CORS 头**（`Program.cs` 只有 `#if DEBUG` 的 `AllowAllOrigins` 全放行，本地调试验不出这个问题），
    这些头必须由网关 / Ingress 提供，且规则要**覆盖 `/session/status`**（它不在 `/connect/` 下，若网关按 `/connect/*` 配置则不会命中）；
    缺了就是浏览器脚本读不到响应、探测落入"未知"而静默失效（§9.2）。
    建议网关的预检响应带 `Access-Control-Max-Age`（如 600）：没有它 Chrome 只缓存预检 5 秒，60 秒一次的探测每次都是 OPTIONS + GET 两个请求。
14. **探测语义（SPA 同一 AT，走 /session/status）**：正常 → `200 {"active":true}`；Admin"踢全部"或"踢整个浏览器"后 →
    `200 {"active":false,"error":"invalid_token"}`，前端收到即本地登出（结束模拟 + 清 OIDC 令牌缓存 + 整页跳到登录页，不再走 end-session，因为会话已被撤销）；
    AT 已过期 → `expired_token`，前端忽略，**不登出**。
    **前端侧确认**：只有 `active:false + invalid_token` 才触发本地登出；`expired_token`、网络错误 / 5xx / 400 / CORS 失败都不登出
    （可临时停 SSO 或让网关返回 502 验证）；被踢后重新登录能正常使用、不出现登录循环；检测到被踢后停止轮询。
    已知限制：踢单个客户端 / 单个 grant 后探测仍 `active:true`（§9.4），AT 过期后 refresh 得 `invalid_grant`，
    前端"取不到本人令牌"连续 2 次且 SSO 发现文档可达时同样本地登出（约 2 个 60 秒周期，§9.2）。
    **依赖解耦确认**：临时停掉 Admin 服务 → `/session/status` 仍正常返回 `active:true`（它不调 Admin）；对照 `GET /connect/userinfo` 此时
    应失败（500/超时），验证探测心跳与 Admin 可用性已解耦（§9.2）。
    **负载**：确认探测频率（每 60 秒，路由切换最短间隔 30 秒）下 QPS 可接受——千级在线 × 1 个页签约 17 QPS，网关对 `/session/status` 限流（§9.2）。
15. **refresh 后令牌含 `sid`**：对 Web / SPA 客户端 refresh 一次，解码新的 id_token（开了 `UpdateAccessTokenClaimsOnRefresh` 的客户端再解码新 AT）
    → 含 `sid` 且等于登录时的 `sid`；App 客户端（token-only 登录）refresh 后不含 `sid`（§9.3）。
16. **登出自动跳转**：带 `id_token_hint` + `post_logout_redirect_uri` 访问 `/connect/endsession` → 登出后自动落到客户端地址
    （配了联合登出 iframe 的客户端约 2 秒后跳转）；不带 `post_logout_redirect_uri` → 停在"已登出"页。**自定义 scheme（移动 App 深链）的
    `post_logout_redirect_uri`**：SSO 对所有页面下发 CSP `sandbox allow-forms allow-same-origin allow-scripts`（`Program.cs`），沙箱里没有
    `allow-top-navigation*`，需在 Chrome / Safari / 移动 WebView 各实测能否被自动拉起（§9.6）。被踢浏览器直接访问 `/connect/endsession` 不得 500（§9.5）。
17. **日志噪声**：被踢会话的前端轮询探测各打一次，核对 SSO 日志里 IS4 的 `User marked as not active: {subject}`（**Error** 级）条数与告警规则：
    前端持续轮询会让它持续出现，必要时在告警里排除该消息，或让前端检测到被踢后停止轮询（§9.1）。
18. **资源侧"每请求校验"（闸门 1，§9.7）**：被踢用户**正持有未过期 AT** 时立即调 Admin API → 必须 401（不再等 AT 过期）；
    踢人后重新登录拿到新 AT → 正常 200。Redis 停掉 → API 仍 200（fail-open），日志出现 Warning。
    Reference 客户端经 introspection 的行为不变（§8）。此项通过后"操作中的被踢用户"才真正即时下线。

## 6. 已知限制 / 待决

### 活跃时间只能近似（仅影响展示与排序，不再影响任何"状态"）

"最近续期时刻"来自已消费旧行的 `ConsumedTime`（每次 refresh_token 轮换写一次）。这带来三类固有偏差；
2026-11-23 移除在线 / 离线判定之后，它们只体现在会话的 `LastRenewedAt` 取值与列表排序上，不会再把任何用户标成"离线"：

- **误差上界 ≈ 客户端的 `AccessTokenLifetime`**：续期只在访问令牌过期时才发生，所以"最近续期"最多比真实
  使用晚一个 AT 寿命（默认 1 小时）。前端展示时标成"最近续期时间"，不要当"最近操作时间"。
- **`RefreshTokenUsage = ReUse` 的客户端没有信号**：不轮换 → 不写 `ConsumedTime`，`LastRenewedAt` 退化为登录时刻。
  Masa `Client` 实体与 IS4 默认都是 `OneTimeOnly`，现网成立；但 `ClientDetailDto` 暴露了该字段，管理员可以改。
  **只在文档标注，不做运行时检测**；改成 `ReUse` 的客户端，其会话的 `LastRenewedAt` 不会前进，列表排序也随之偏后。
- **纯门户用户**：只有 `sso_session` 行、没有 `offline_access` 客户端时，`CreationTime` 只在登录时写一次，
  不随门户活动刷新 → `LastRenewedAt` 恒为登录时刻。修复需要在门户请求热路径写库，风险与收益不成比例，暂不处理；
  该用户照常在列表中、可被踢。

### 其他

- 列表接口的搜索与分页仍在内存里做；候选用户的粗筛已下推到 SQL：只取"有存活行（`ConsumedTime == null`）"用户的
  `DISTINCT SubjectId`，不对整张 `PersistedGrant` 做 `GROUP BY` 聚合、回传每个有 grant 的用户一行（闲置 grant 默认保留 30 天，
  聚合的开销随闲置量增长）。载入候选用户的行之后再在内存里精确复核（存活会话、按存活会话的最近续期排序），
  画像只取最终出现在结果里的用户。**没有在线阈值之后，列表规模 = 所有有存活会话的用户**（refresh_token / 门户行
  绝对寿命默认 30 天），比此前默认的 `OnlyOnline=true` 大，接口又常被前端轮询，注意分页与轮询频率。
  `PersistedGrant` 上没有 `CreationTime` / `ConsumedTime` 的索引，粗筛仍是一次带过滤条件的扫描（只是不再聚合、回传很少的行）；
  用户规模达到万级、或表规模很大时，可再评估加索引（需要 PG / SqlServer 各一份迁移）并把 `Search` 与画像查询一并下推。
- backchannel 仅覆盖有 refresh_token 且配置了 `BackChannelLogoutUri` 的客户端；客户端侧 HTTP 失败不重试。
  纯前端 SPA（静态站点）没有可接收 back-channel POST 的宿主，被踢的发现靠 §9.2 的 /session/status 探测心跳；该方式只覆盖"踢全部 / 踢整个浏览器"，
  不覆盖"单客户端 / 单 grant"（§9.4）。
- **App 会话实际上收不到 backchannel**：`BackChannelLogoutSessionRequired` 在 IS4 与 Masa 实体上都默认 `true`，
  而无 sid 的 App 目标无法满足该要求，`KickBackChannelLogoutService` 会跳过并告警。
  所以"近实时下线"只对 Web（code 流）且有服务端接收端的客户端成立（纯前端 SPA 见 §9），App 只能在下一次 refresh 时拿 `invalid_grant`。
  **对 App 的承诺是"在 AT 寿命内收敛"，不承诺实时**：被踢后 App 仍可凭未过期的 AT 调用 API，直到 AT 过期并 refresh 失败
  （最坏 ≈ AT 寿命 + 5 分钟时钟偏差，平均约一半）。前端 / 接口文档 / 运营口径都不要写"立即下线"；
  要把窗口压到分钟级，靠缩短 App 客户端 AT（§7），而不是靠通知。

#### 已评估、暂不做的 App 实时性升级路径

当前目标是**分钟级收敛**且**没有可复用的长连接 / 推送通道**，所以只做"服务端权威状态 + 短 AT"这一层。以下路径评估过，
需求升级到"秒级"时再启动，不要在没有明确需求时先做：

1. **资源 API 层 `(sub, clientId)` 水位线**：踢人时写 Redis 水位线（与现有 SSO Cookie 水位线同模式，键换成 `(sub, clientId)`，
   TTL ≥ AT 寿命即可），各资源 API 校验 JWT 时比对 `iat`/`auth_time` 早于水位线即 401。能把窗口降到接近 0，
   代价：每个资源 API 每请求多一次 Redis 读，且**所有**接受该 App 令牌的资源服务都要接入同一个校验中间件，漏接入一个就是旁路
   （Admin 的 JwtBearer 关了 `ValidateAudience`，任何 SSO 令牌都能进 Admin；其他资源服务的受众校验情况需逐个确认）。
   当前 JWT 本地验签的无状态优势会丢一部分。
2. **推送 / 长连接通知**（FCM / APNs 静默推送、WebSocket、SSE）：Admin 踢人后推一条"会话失效"让 App 立刻 refresh 并发现被踢。
   代价：需要新建并运维通道、设备 token 管理，且推送是尽力而为（不可靠），仍须配合路径 1 或短 AT 兜底。本仓库目前没有这类通道。
3. **`AccessTokenType=Reference`**（逐客户端）：删除 grant 即 401，但每次 API 调用都要走 introspection，成本与路径 1 同量级。
4. 行业参考（仅供对照）：跨服务的会话撤销事件有 OpenID **Shared Signals / CAEP**，Microsoft 的 Continuous Access Evaluation
   走的是"资源端订阅撤销事件 + 短 AT"，本质与路径 1 + 2 的组合同类。

- 踢人的"快照"与"删行"是两次查询：二者之间新登录产生的行会被删掉（删行按过滤条件而非快照主键，令牌一定失效），
  但不在快照里，所以不会进 backchannel 目标与审计的客户端清单。要消除需要事务/`DELETE ... RETURNING`
  （PG 与 SqlServer 写法不同，EF 不支持），收益仅是极窄竞态下的通知完整性，暂不处理。
- `KickRequestConsumer` 对"消息已被 MAXLEN 裁剪、但仍在 PEL 里"的条目只跳过不 ACK（XCLAIM 对这类条目返回
  不带 Id 的空条目，无法直接 ACK，Redis 5.0 与 6.2 实测都不会自动清理）。触发条件是消费者宕机期间 Stream 积压超过约 1 万条，
  踢人是低频操作，暂不处理。
- sid 水位线只按"实际被删行"的 sid 写，不按请求里的 `SessionId` 直接写：sid 水位线键里没有 SubjectId，
  直接写会让"主体 B + 主体 A 的 sid"这种请求误踢 A 的浏览器。因此整浏览器踢人若没匹配到任何行
  （例如该浏览器在上线前登录、没有 `sso_session` 行），不会拒绝它的门户 Cookie；需要强制拒绝时请用"踢全部"（写 sub 水位线）。

## 7. App 实时性分层 SOP（踢人生效时延的运营指南）

踢人链路保证 **refresh_token 删除即失效**，但对 App 的强制力上界是手里的 access_token：
资源端本地校验 JWT 时不问 SSO，"有效性"刻在令牌自身（签名 + exp）。行业（Auth0 / Okta / Cognito / Keycloak /
Firebase）全部是同一语义——**App 端踢人窗口 = AT 剩余寿命**。压缩窗口的手段按层叠加，不要跳级上重方案：

- **L0 撤 refresh_token（已实现，一切方案的底座）**：App 下一次 refresh 得 `invalid_grant` → 本地登出。
  Web 渠道对有服务端接收端的客户端已近实时（backchannel 秒级送达 + 门户 Cookie 水位线立即拒）；纯前端 SPA 无接收端，
  靠 §9.2 的 /session/status 探测心跳（令牌水位线判定 + 前端轮询）；App 渠道窗口 = AT 剩余寿命（默认 ≤ 1h）。
- **L1 缩短 App 客户端 AT 寿命（零代码，推荐首选）**：管理端把 App 客户端 `AccessTokenLifetime` 从默认 3600s
  调到 600-900s（10-15 分钟），窗口随之降到分钟级。代价：`/connect/token` 的 refresh QPS 约升到原来的
  4-6 倍（1h → 15min），按在线 App 用户数估算容量。
- **L2 推送通知触发本地登出（UX 改进，不是强制手段）**：踢人后经 FCM/APNs/厂商通道推送"你已被下线"，
  App 收到即本地登出。推送不保证送达（杀进程/拒授权），强制力仍由 L0/L1 兜底——产品文案不要承诺"立即下线"。
  推送基础设施不在本仓库，仅在此登记为接入点（消息可复用 `KickRequestConsumer` 的处理位置扇出）。
- **L3 reference token + introspection（个别高安全客户端，见 §8）**：该客户端的 AT 改为 opaque 句柄，
  资源端每请求（或每缓存周期）问 SSO `/connect/introspect`，踢人删行后下一次请求即 401。
  **启用前提：该客户端的整个 API 面都已接 introspection（或走统一网关）**，否则未接入的服务会拒收 opaque 令牌。
- **L4 长连接踢下线通道（IM 级实时，暂不建设）**：SignalR/WebSocket/MQTT 推踢下线事件，秒级强制；
  钉钉/微信类产品能力，需要连接基础设施与 App 常驻连接，超出 IdP 范畴。

### 在线阈值（已移除）

2026-11-23 起列表不再判定在线 / 离线，DCC `OnlineUser:OnlineThresholdMinutes`、"阈值 ≥ 2 × 最大 AT 寿命"的联动公式
与运行时告警（`WarnThresholdTooSmall`）一并删除：缩短（L1）或调大客户端 `AccessTokenLifetime` 都**不需要**再同步任何阈值。
DCC 里遗留的 `OnlineUser:OnlineThresholdMinutes` 已无代码读取，可直接删除，不删也无害。

### App 端处理契约（客户端必须实现）

1. 携 AT 调 API 得 **401** → 先做一次 refresh；refresh 得 `invalid_grant`（或 400）→ **本地登出**，禁止无限重试；
2. `invalid_grant` 本身就等价于"会话被终结"——踢人、单活策略顶号、撤销三者在 App 侧同形，统一按登出处理；
3. 被顶号（单活策略）与被踢人对 App 是同一体验：静默登出到登录页，不弹错误对话框。

## 8. Reference Token + Introspection SOP（L3 落地，踢人即时 401）

原理：`AccessTokenType=Reference` 的客户端，其 AT 不是 JWT 而是**指向 auth.PersistedGrant `reference_token` 行的
opaque 句柄**——放弃了"自证明"能力来换"中心吊销"能力。资源端无法本地校验它，每请求（或每缓存周期）拿它问
SSO `/connect/introspect`；踢人删除该行（`FilterForKick` 现有行为，已测试锚定）后，**下一次 introspection 即返回
inactive → 401**，踢人窗口 = 0（或缓存秒数）。签发侧 SSO 零开发（IS4 内置端点 + 客户端配置项），改造全部在**校验侧**。

### 上线约束（先读这一条再决定给哪个客户端开）

**客户端切 Reference 是"全 API 面"承诺**：opaque 令牌只能被已接 introspection 的资源端校验，该客户端调用的所有
服务（含其他仓库的 Masa 服务/网关）未接入就直接全量 401。启用顺序：
1. 先让目标客户端的**全部**被调服务拷贝 Admin 的接线（见下），各自在 DCC 配好密钥；
2. 确认这些服务运行正常（此时所有 JWT 客户端不受任何影响——接线对 JWT 透明）；
3. 最后才在客户端管理（`ClientDetailDto.AccessTokenType`）把目标客户端切成 `Reference`。
   有统一网关时优先只改网关。回滚 = 把客户端切回 `Jwt`，立即生效。

### 接入步骤

- **SSO/签发侧（零代码）**：管理端给 auth API 对应的 **ApiResource** 配置 SharedSecret（`api/sso/apiResource`，
  `ApiResourceDetailDto.Secrets`；IS4 约定 introspection 调用方以 **ApiResource 名为 ClientId、其 SharedSecret 为
  ClientSecret** 认证）。
- **资源侧（Admin 已落地，其他服务按"拷贝包"接入）**：
  1. 引包 `Duende.AspNetCore.Authentication.OAuth2Introspection`（原 IdentityModel 包已归档下架，Duende 是
     IdentityServer 团队官方继任者，7.0.2 带 net10.0 TFM；经 `Directory.Packages.props` 统一版本）；
  2. 拷贝 §9.7"其他服务接入"列出的**拷贝包**。**不是只拷 `MixedBearerAuthentication.cs`**：它的 jwt scheme 自带踢人水位线的每请求校验，
     依赖 `KickWatermarkValidator.cs` 与 Contracts 的 `KickWatermark.cs` / `OnlineUserConsts` 键成员
     （`Masa.Auth.Contracts.Admin` 没有发布到 NuGet，别的仓库引用不到）；宿主前提（Redis、`MapInboundClaims=false`）也在那一节；
  3. `Program.cs` 把 `AddJwtBearer("Bearer", ...)` 换成 `AddMixedBearerAuthentication(ssoUrl, dccDefaultConfig, jwtOptions => { 原JWT配置原样搬入 })`。
     未配密钥时 Reference / introspection 相关行为与历史完全一致，可以先合代码后配密钥；
     水位线检查不依赖这组密钥、随代码即生效，所以宿主的 Redis 前提要先满足。
- **DCC 配置**：`IdentityServer:IntrospectionClientId`（ApiResource 名）/ `IdentityServer:IntrospectionClientSecret`
  （其 SharedSecret）配齐即启用；`IdentityServer:IntrospectionCacheSeconds` 默认 0=关缓存。

### 行为细节（实现锚定，排障先看这里）

- **缓存默认关闭**：Duende 包默认缓存 active/inactive 结果 **5 分钟**，会把踢人生效拖到 ≤5 分钟，因此默认以
  `HybridCacheEntryFlags.DisableLocalCacheWrite | DisableDistributedCacheWrite` 禁写两层（永不命中）；
  `IntrospectionCacheSeconds>0` 时开启按秒缓存，踢人窗口变为 ≤ 该秒数（RFC 7662 要求缓存不超 exp，包已处理）。
- **分流**：`TokenSchemeSelector` 按令牌形状路由——恰好三段非空 '.' 分段 → jwt 本地校验；形如 reference 句柄
  （长度 16～128、全部为 base64url 字符 `A-Za-z0-9-_`；IS4 默认句柄是 43 字符）→ introspection；**两者都不像的垃圾凭据
  也走 jwt，在本地 401，不向 SSO 发 introspection 请求**。introspection 默认不缓存（连 inactive 也不缓存），若任何非 JWT 形状都转发，
  匿名调用方随便填个字符串就能让资源端对 SSO 发一次 HTTP 往返，等于把 SSO 暴露成可被放大的目标。
  仍然剩下的口子：形状合法的随机句柄照常被转发，要进一步收敛请开 `IntrospectionCacheSeconds` 或在网关限流。
  若自定义了 `IHandleGenerationService` 且输出超出上述区间 / 字符集，Reference 客户端会被本地 401——改生成器时同步改
  `TokenSchemeSelector.LooksLikeReferenceHandle`。无 Bearer 凭据走 jwt（历史行为）。测试锚定于 `MixedBearerAuthenticationTests`。
- **对外 scheme 名不变**：默认 scheme 仍是 "Bearer"（PolicyScheme），`[Authorize]`、挑战头、现有调用方无感。
- **claims 对齐**：introspection 响应按 claim 原名透传（reference token 存的就是签发时的全量 claims），与 JWT +
  `MapInboundClaims=false` 同口径；`NameClaimType=IdentityClaimConsts.USER_NAME` 对齐 Masa identity。冒烟 §5.12 核验。
- **HTTP 细节**：introspection 后端走包内命名客户端（10s 超时 + 自签证书豁免，镜像 JwtBearer 的 BackchannelHttpHandler；
  .NET 10 移除了 `ConfigurePrimaryHttpHandler`，主处理器经 `UseSocketsHttpHandler(Action<SocketsHttpHandler, IServiceProvider>)` 配置）；
  discovery 经 `DiscoveryPolicy.RequireHttps=false` 发现 `/connect/introspect`。
- **容量**：缓存关闭时每个 Reference 客户端请求多一次 SSO introspection 往返（进程内对同 token 并发请求有
  in-flight 去重）；introspection 端点 QPS ≈ 该客户端 API QPS。SSO 不可用时这些请求 401——Reference 客户端的
  可用性与 SSO 强耦合，这是"即时吊销"换来的代价，高安全客户端才值得。
- **与 §7 的组合**：Reference 客户端的实时性由 introspection 保证，AT 寿命可维持默认（不必调短）；短 AT（L1）
  只用于仍走 JWT 的 App 客户端。两者不冲突。

## 7. App 接入约定与客户端配置

对 App 的承诺见 §6：**AT 寿命内收敛，不承诺实时**。本节是把这个窗口压到分钟级所需的配置，以及 App 端必须遵守的约定。

### 7.1 缩短 App 客户端的 AccessTokenLifetime（配置，非代码）

**现状（已核对代码）**：

- Masa `Client` 实体默认 `AccessTokenLifetime=3600`、`RefreshTokenUsage=OneTimeOnly`、`RefreshTokenExpiration=Sliding`；
  属性是 private setter，由 DTO 经 Mapster 写入。
- `AddClientDto` **没有** `AccessTokenLifetime` 字段，新建客户端一律是 3600；`ClientDetailDto.AccessTokenLifetime`
  在客户端编辑时可改。
- 不在代码里给 `Native` 客户端默认 900，原因：实体来自外部包；且 `ClientType`（Web / Spa / Native / Machine / Device）描述的是
  接入形态，与"是否走 token-only 登录（App 渠道）"并不一一对应——按类型改默认值会误伤。**逐客户端配置**。

**目标值**：App 类客户端 **600～900 秒**（10～15 分钟），最坏收敛 ≈ AT + 5 分钟 ≈ 15～20 分钟；Web 客户端不动。

- 不要低于 300 秒：资源侧 JwtBearer 默认 5 分钟时钟偏差，更短的 AT 实际有效期仍 ≥ AT + 5 分钟，收益被偏差吞掉，只剩 refresh 开销。
- `RefreshTokenUsage` 必须保持 `OneTimeOnly`：在线活跃信号依赖已消费行的 `ConsumedTime`（§6），`ReUse` 会让列表判定失效。
- 开销：AT 900 秒时每个活跃 App 会话约 96 次 refresh / 天，每次 1 次插入 + 1 次标记 + 1 次修剪删除（§1）；用户规模大时先评估库压力。
- 缩短只影响**之后签发**的 AT，已签发的 AT 仍按原寿命有效，所以存量用户最多需要一个旧 AT 寿命的过渡期。

**存量 App 客户端的调整**（二选一）：

1. 在 Admin 客户端管理界面（Admin 前端在本仓库之外）编辑该客户端的 `AccessTokenLifetime`；
2. 一次性 SQL（按 `ClientId` 列出 App 客户端，不要按 `ClientType` 批量改）：

```sql
-- PostgreSQL
UPDATE auth."Client" SET "AccessTokenLifetime" = 900 WHERE "ClientId" IN ('<app-client-id>', ...);
-- SQL Server
UPDATE [auth].[Client] SET AccessTokenLifetime = 900 WHERE ClientId IN (N'<app-client-id>', ...);
```

   直改库之后必须刷新 OIDC 缓存：`POST api/sso/client/SyncOidc`（`SyncOidcCommand` → `ResetAsync`）；
   不调的话要等每天 00:00 的 `SyncOidcRedisJob`，在此之前 SSO 仍按旧值签发。

### 7.2 App 接入约定（写进 App 开发文档）

1. **HTTP 全局拦截器**：API 返回 401 且 `WWW-Authenticate` 带 `invalid_token`（AT 过期）→ 用 refresh_token 刷新一次并重放原请求；
   刷新失败则清空本地票据、回登录页。业务代码不要各自处理 401。
2. **refresh 遇到 `invalid_grant` 一律视为"被踢或会话失效"**，统一文案"登录已失效，请重新登录"。IS4 的 `invalid_grant` 不带原因，
   客户端无法区分"被管理员踢 / 被同账号新登录顶掉（§1 单活策略）/ refresh_token 过期 / 用户改密"，不要尝试区分，也不要自动重试。
3. **前台恢复时主动 refresh**：App 从后台回到前台时检查 AT 剩余寿命，不足就 refresh 一次。在后台超过 AT 寿命后，
   用户一回来就能发现被踢，而不是等第一个业务请求 401。
4. **不得缓存已消费的 refresh_token**：`OneTimeOnly` 下每次 refresh 都返回新的 refresh_token、旧的立即作废；
   必须用新值**原子替换**本地持久化的票据，只保存最新的一个。
5. **refresh 单飞**：同一时刻只允许一个 refresh 请求在途，其余请求等它的结果。`OneTimeOnly` 下并发用同一个 refresh_token
   刷新，后到的会得到 `invalid_grant`，按第 2 条处理就会把正常用户误登出；同理，refresh 响应丢失后用旧 token 重试也会得到
   `invalid_grant`（服务端已轮换，与是否清理已消费行无关），应按第 2 条处理而不是反复重试。
6. **单活语义**：同账号在同一 App 客户端上多设备登录，后登录者顶掉先登录者（§1）；被顶的设备下次 refresh 走第 2 条。

## 9. 被踢检测补强：令牌水位线钩子 + /session/status 探测心跳（SPA 渠道）

**背景**：前端是 nginx 托管的 WASM 静态站点，没有任何能接收 back-channel POST 的宿主；未接入闸门 1 的资源服务只验 JWT 签名、不查吊销，
所以被踢后访问令牌在剩余寿命（默认 3600s）内依旧有效，浏览器"提示成功但仍在线"。§2 的 Cookie 水位线只管门户登录态，管不到这个令牌。
本节补两样东西：**令牌侧的被踢判定**（复用 §2 写下的同一对水位线）和**前端可轮询的轻量探测端点**（`GET /session/status`，§9.2）。Cookie 侧判定不变。

### 9.1 `IsActiveAsync` 钩子（"是否被踢"的唯一事实来源）

- **位置**：`UserProfileService.IsActiveAsync`。IS4 的 `ITokenValidator.ValidateAccessTokenAsync` 校验访问令牌（JWT 或 reference 句柄）成功后会回调它
  （caller = `AccessTokenValidation`，反编译 4.1.2 确认），返回 `IsActive=false` 即判 `invalid_token`。
  **只在该 caller 下检查**；authorize / refresh / 授权码 / 用户名密码等其它 caller 一律放行，不碰登录与续期流程
  （被踢会话的 refresh 行早已被 Admin 删除，续期天然 `invalid_grant`；浏览器 Cookie 由 `SsoKickWatermark` 拒绝）。
- **判定**：取令牌的 `sub` / `sid` / `auth_time`，经 `IKickWatermarkReader`（生产为 `RedisKickWatermarkReader`，与 Cookie 侧读同一对
  `online:kicked-at:sub:{sub}` / `online:kicked-at:sid:{sid}` 键，一次 MGET，sid / sub 取较晚者）；令牌的 `auth_time`（秒）早于水位线
  （毫秒折算成秒、向下取整）→ 被踢。与 Cookie 比较 `IssuedUtc` 同构：被踢后重新登录得到的令牌 `auth_time` 更晚，自然通过，
  30 天 TTL 内不会形成登录循环；踢人同一秒内的重登按"未被踢"处理（宁可放过同一秒内的极小窗口，也不误伤刚重登的用户）。
  键拼接、取较晚者、比较公式都在 Contracts 的 `KickWatermark` 里（`KeysFor` / `Latest` / `IsKicked`）：
  SSO 与资源服务各自用自己的 Redis 客户端做一次 MGET，其余共用同一份代码，判定不会漂移。
- **fail-open 的三种情形**：缺 `sub`；缺 `auth_time`（IS4 签发的令牌正常都带，含 token-exchange 签出的模拟令牌——其 `auth_time` 是兑换时刻，
  所以被模拟用户被踢后，经 IS4 校验的路径上模拟会话同样被切断；缺失只会来自非常规令牌）；Redis 读取异常（记 Warning）。
  这与 Cookie 侧的 fail-closed 相反：踢人本就是"尽快下线"的尽力语义，不能因为水位线读取失败让 userinfo / 模拟登录整体不可用。
- **受益的路径**（凡经 IS4 `ITokenValidator` 的都生效）：`/session/status`（前端探测心跳，见 §9.2）、
  `/connect/userinfo`（业务资料端点，判定同源）、
  `/connect/introspect`（§8 的 Reference 客户端，删行本来就即时失效，水位线再叠一层）、token-exchange 校验 `actor_token`
  （被踢的管理员不能再靠旧 AT 发起模拟）。
  **不受益**：未接入闸门 1 的资源服务本地只验 JWT 签名、不经 IS4，仍是"AT 寿命内收敛"（§6 / §7 的口径）；
  **Admin API 已接入闸门 1（§9.7）**——JWT 验签后比对水位线，被踢后下一次调用即 401，不再是"AT 寿命内收敛"。
- **日志噪声**：IS4 的 `TokenValidator` 对 `IsActive=false` 记 **Error** 级 `User marked as not active: {subject}`。被踢会话的前端若持续轮询，
  这条日志会持续出现；我们自己的钩子另记一条 Information（`Access token of subject ... rejected: logged in before the kick watermark ...`）。
  告警规则按 Error 计数的话需要排除该消息（冒烟 §5 第 17 项）。

### 9.2 探测方式：`GET /session/status` 轻量心跳端点

- **用途**：前端（Stack.Components 的 SessionRevocationWatcher）用本人 AT 低频轮询（启动后 3 秒首次探测，之后每 **60 秒**一次，
  路由切换也触发、最短间隔 30 秒，请求超时 10 秒），得知"自己的会话是否已被 Admin 踢下线"，命中后本地清态并回到登录页。请求头 `Authorization: Bearer <access_token>`；
  不接收任何 sub / sid 参数，只回答"调用方自己的令牌是否仍有效"，没有枚举他人会话的面。
  实现只是 `ITokenValidator.ValidateAccessTokenAsync` 的一层薄封装——判定全在 §9.1 的钩子里，
  所以与 userinfo / introspection / token-exchange 校验 actor_token 行为永远同源。
- **为什么不用 `/connect/userinfo` 探测**（决策记录，含反复）：userinfo 每次都经 `GetProfileDataAsync`
  打一次 Admin 的 profile RPC（`GetClaimValuesAsync`），**且该调用无异常保护，Admin 抖动时 userinfo 直接 500**。
  探测是全家桶**每个打开的 UI 标签页**都会跑的长期心跳（MASA 各系统 UI 都装 Stack.Components），
  把纯探测流量灌进权限核心服务、并让探测可用性依赖 Admin，都是不必要的结构性成本。
  本端点依赖链最短：JWT 验签 + 一次 Redis MGET（经 §9.1 钩子），**零 Admin 调用**。
  曾两度反复（先建 `connect/kick-status` → 以"契约简洁"为由删除改用 userinfo → 依据更新后恢复），
  最终依据：探测的定位是**长期心跳**，第一设计约束是"轻、依赖少"，而不是端点数量。
  恢复时定名为 `/session/status`（经确认选用）：它不是 OIDC 协议端点，不占 `/connect/` 命名空间。
  userinfo 保留其本来职责（业务资料端点）；两个端点的判定同源（同一个钩子），不存在判定漂移。
- **路径是跨仓库契约**：SSO 侧是 `SessionStatusController.Path`，Components 侧是 `SessionRevocationWatcher.SessionStatusPath`，
  两边都有测试锚定字面量 `/session/status`（SSO：`Is4PipelineTests` 的 `Session_status_route_is_the_cross_repo_contract_literal`；Components：`SessionRevocationWatcherTests` 的 `Endpoint_*`）。
  曾出现过 Components 仍写 `/connect/kick-status`、与 SSO 实际路由不一致：探测拿到 404 被当作"未知"放行——**不报错，只是被踢后的空闲页签永远不会被探测带走**。
  所以改路径必须两个仓库一起改。
- **响应**（均带 `Cache-Control: no-store`，结果随令牌与水位线变化，任何中间层都不能缓存）：

| 状态 | 响应体 | 含义 |
|---|---|---|
| 200 | `{"active":true}` | 令牌有效且其会话未被踢 |
| 200 | `{"active":false,"error":"invalid_token"}` | 被踢 / 验签失败 / 客户端被禁用 / 垃圾令牌 |
| 200 | `{"active":false,"error":"expired_token"}` | AT 已过期：**不等于被踢**，前端忽略（令牌续期由 OIDC 自身处理） |
| 400 | `{"active":false,"error":"invalid_request"}` | 没带、或格式不对的 `Authorization: Bearer` |

- **ClockSkew 注意**：IS4 的 `TokenValidator` 未设置 `TokenValidationParameters.ClockSkew`（沿用默认 **5 分钟**）——
  AT 过期后 **≤5 分钟内**探测仍返回 `active:true`（userinfo / introspection 同样如此），`expired_token` 最迟在"过期 + 5 分钟"才出现。
  这是 IS4 默认行为而非缺陷；对契约无破坏（前端本来就忽略 `expired_token`，晚出现无害），但运营对"过期窗口"的口径应把 skew 计入。
  已由测试锚定（`Session_status_reports_expired_token_for_an_expired_access_token`，用 `exp` 在 1 小时前的手工签名令牌绕过等待）。

- **验证结果一律 200、不用 401**：跨域脚本要能读到响应体（跨域 401 在网关层是否带 CORS 头不受 SSO 控制）。
  `active` 字段语义与 RFC 7662 introspection 对齐，但本端点面向**本人浏览器心跳**、不做 client 认证。
- **路径与 CORS（决策：SSO 侧暂不做 CORS 接线，跨域放行依赖网关）**：`/session/status` 有意不在 `/connect/`（OIDC 协议端点命名空间）下。
  SPA 在别的源上带 `Authorization` 头调用它，必先预检，响应要带 CORS 头。**SSO 自身在 Release 下不发任何 CORS 头**：
  `Program.cs` 里唯一的 CORS 配置是 `#if DEBUG` 的 `UseCors("AllowAllOrigins")`（全放行，本地调试验不出这个问题）；
  IS4 默认的 `ICorsPolicyService` 不放行任何来源，而本仓库客户端来自自定义 `MasaClientStore`，IS4 自带的两套"按客户端配置放行"的实现
  （`InMemoryCorsPolicyService` / EF 的 `CorsPolicyService`）都没有注册。实测（Release 形态的 IS4 管道）：
  `/.well-known/openid-configuration`、`/connect/token`、`/connect/userinfo`、`/connect/revocation`、`/session/status` 的预检响应都没有 `Access-Control-Allow-Origin`。
  由此推断 `/connect/userinfo` 等端点线上能被浏览器跨域读取，靠的是 SSO 之外的层（网关 / Ingress，或同源部署）——仓库里没有这部分配置，需向运维确认。
  **Release 部署要点**：网关的 CORS 规则必须**覆盖 `/session/status`**（若规则按 `/connect/*` 路径配置则不会命中它），
  否则预检拿不到 `Access-Control-Allow-Origin`、浏览器拦截响应，Components 的探测落入"未知"——不报错，也不会把被踢的空闲页签带走。
  建议网关给预检响应带 `Access-Control-Max-Age`（如 600）：探测每 60 秒一次且带 `Authorization`（非简单请求），
  没有它 Chrome 只缓存预检 5 秒，等于每次探测都是 OPTIONS + GET 两个请求。
  **将来要在 SSO 侧自己做时**：① 把路径加进 `IdentityServerOptions.Cors.CorsPaths`（IS4 只对 `CorsPaths` 内的路径做 CORS，按路径字符串匹配，
  默认只含上面列的前四个）；② 注册自己的 `ICorsPolicyService`（IS4 默认全拒；`IMasaOidcClientStore` 只有 `FindClientByIdAsync`、不能枚举客户端，
  客户端上的 `AllowedCorsOrigins` 读不出来用，白名单只能来自配置）；③ 可选 `CorsOptions.PreflightCacheDuration`。
  **必须与网关二选一**：两边同时发 `Access-Control-Allow-Origin`，浏览器遇到重复值会直接拦截，可能连原本正常的 `/connect/userinfo` 一起弄坏。
- **前端判定约定**（与 Components 的 `SessionRevocationWatcher` 实际行为一致）：只有 **`200 + active:false + invalid_token`**
  触发本地登出（结束模拟 + 清 OIDC 令牌缓存 + 整页跳到登录页；不走 end-session，因为会话已被撤销，门户 Cookie 也已被水位线拒绝）；
  `expired_token`、网络错误 / 5xx / 400 / CORS 失败 / 超时都不当被踢（不能因为网络抖动或服务端故障把用户登出）；
  检测到被踢后**停止轮询**（§9.1 日志噪声）。
  另有一条兜底：**严格连续** 2 次"取不到本人令牌"（中间夹任何别的结果都清零）、且 SSO 的 OIDC 发现文档可达，同样本地登出
  （refresh 已因 `invalid_grant` 失效的情形，§9.4；SSO 自己连不上时续期失败说明不了任何问题，不登出）。
  **有意没做**（是取舍，不是遗漏）：探测间隔抖动、页签不可见时暂停、多标签页去重、登出前再走一次续期确认、401 拦截器。
  理由：刚性约束只有"收敛 ≤ 60 秒、探测可用性不依赖 Admin"，这些优化都还没有数据表明需要；
  需要时再加，不要在没有负载数据时预先复杂化。401 拦截器（业务接口收到 401 立即触发一次探测）列入后续项（§10.5）。
- **负载与限流**：企业内部量级（千级在线 × 每 60 秒 ≈ 17 QPS；开 N 个页签就是 N 倍，页签间未去重）无感；端点匿名可达、
  非 JWT 形状令牌会触发一次 grant store 点查，网关层应对该路径限流。
- **退路**：若未来前端更愿意复用 userinfo，契约 `200 + active` 的判定规则不变，换 URL 即可。

### 9.3 refresh 时回填 `sid`

- **问题**（反编译 IS4 4.1.2 确认）：IS4 只在 authorization_code 分支给 `ValidatedRequest.SessionId` 赋值，refresh 分支恒为空，而 `sid` claim
  只在它非空时才写入令牌。所以 **refresh 之后的 id_token 必然没有 `sid`**；access_token 只有客户端开了 `UpdateAccessTokenClaimsOnRefresh` 时才会重新签发
  而丢 `sid`（默认 false，复用落库旧 AT 的 claims，`sid` 保留）。
- **做法**：`CustomTokenRequestValidator.BackfillSessionIdOnRefresh`——refresh 请求且 `ValidatedRequest.SessionId` 为空时，取 refresh token
  落库行的 `SessionId` 回填。App 链（refresh token 本身没有 sid）不回填；请求上已有值不覆盖；非 refresh 授权类型不动。
  它在 `RevokeStaleAppSessionsAsync` / `PruneConsumedRefreshTokensAsync` 之前执行，对二者无影响（前者显式排除 refresh，后者的链键仍取落库行）。
- **价值**：① 开了 `UpdateAccessTokenClaimsOnRefresh` 的客户端，"踢整个浏览器"的 sid 水位线才能命中续期后的 AT；
  ② 前端能用 id_token 里的 `sid` 识别"我踢的是不是自己这个浏览器"。回填上线之前签发的令牌没有 `sid`，只有 sub 级水位线（踢全部）能命中它们。

### 9.4 探测的覆盖范围（局限，必须告知前端与运营）

令牌钩子读的就是 §2 写下的水位线，所以**只覆盖会写水位线的踢法**：

| 踢法 | 写入的水位线 | 令牌钩子 / 探测心跳能否发现 |
|---|---|---|
| 踢全部（仅 SubjectId） | `sub`（无条件写，即便没匹配到行） | ✓ |
| 踢整个浏览器（SubjectId + SessionId） | 被删行涉及的 `sid` | ✓，前提是令牌带 `sid`（§9.3），且该浏览器至少匹配到一行；匹配不到（如上线前登录、没有 grant / `sso_session` 行）则不写，需强制时用"踢全部"（§6） |
| 单个客户端（SessionId + ClientId） | 不写 | ✗ 探测仍 `active:true`、refresh 仍成功 |
| 单个 grant（GrantKey） | 仅当删的是门户行才写该 sid | ✗ App 会话行不写水位线 |

后两者的收敛仍靠 refresh 失败（AT 过期后得 `invalid_grant`）；此时前端取不到本人令牌，Components 严格连续 2 次（约 2 个探测周期）
且 SSO 发现文档可达就本地登出（§9.2），不必等业务请求撞上 401。要让探测覆盖"单个客户端"，需要新增 `(sid, clientId)` 级水位线并让钩子多读一个键；
"单个 grant"的令牌里没有对应 grantKey 的 claim，无法按令牌判定。两者都评估过，**默认不做**（需求升级时再启动，与 §6 的路径 1 同类）。

### 9.5 `ClientUserSession` 的空会话保护

被水位线拒绝的 Cookie 没有 principal，`GetSessionIdAsync()` 为 null。IS4 的 `IdentityServerMiddleware` 在响应开始（`OnStarting`）阶段，
只要登出标志被置位就会调用 `GetLogoutNotificationContext()` → `ClientUserSession.GetClientListAsync()`；旧实现拿 null 当分布式缓存键，
抛异常使该请求 500，连同已写入的"删除 Cookie"响应头一起丢失——被踢的浏览器会对 SSO 的任何请求（含 `endsession`）反复报错。
现在没有会话时直接返回空列表（IS4 对空列表返回 null 的通知上下文，不发 back-channel），`AddClientIdAsync` 无会话时只交给基类。
`KickWatermarkTests` 覆盖。

### 9.6 登出页自动跳转

- `LogoutOptions.AutomaticRedirectAfterSignOut` 默认值 `false` → `true`。这是**全局默认值变更**：所有带 `post_logout_redirect_uri` 的客户端登出后
  都会自动回到客户端，不再停在"已登出"页手动点按钮；没有 `post_logout_redirect_uri` 时仍停在该页。
- 由 `Loggedout` 组件在首次渲染后用 `NavigateTo(uri, forceLoad: true)` 自行跳转；存在联合登出 iframe（`SignOutIframeUrl`）时先等 2 秒让它加载。
  原 `wwwroot/js/signout-redirect.js` 已删除：它导入的 `~/js/signout-redirect.js` 不是合法的 JS 模块路径，且靠 `window.load` 跳转
  （Blazor 导入时它早已触发）、按 `a.PostLogoutRedirectUri` 找锚点（按钮上从来没有这个 class）——这三处缺陷使它即使被启用也跳不了。
- **局限**：SSO 对所有页面下发 CSP `sandbox allow-forms allow-same-origin allow-scripts`（`Program.cs`），沙箱里没有 `allow-top-navigation*`；
  自定义 scheme（移动 App 深链）的 `post_logout_redirect_uri` 能否被自动拉起取决于浏览器对沙箱文档的策略，**需实测**（冒烟 §5 第 16 项）。

### 9.7 资源服务"每请求校验"（闸门 1，Admin 参考实现）

**解决的问题**：资源服务（Admin API 等）只验 JWT 签名、不经 IS4——被踢用户的 AT 在剩余寿命内仍可调通 API。
§9.1 的钩子只覆盖"凡经 IS4 校验"的路径（userinfo / 探测 / introspection / actor_token），管不到资源侧本地验签。

**实现**：`MixedBearerAuthentication`（Admin）在 jwt scheme 的 `OnTokenValidated` 里调用 `KickWatermarkValidator`
（同目录独立文件，"读 claim → 读水位线 → 判定"三步分开，可单独测试）：验签成功后读令牌的 `sub` / `sid` / `auth_time`
（`MapInboundClaims=false`，claim 原名），对同 Redis 实例一次 MGET `online:kicked-at:sid:{sid}` / `online:kicked-at:sub:{sub}`
（键拼接 `KickWatermark.KeysFor`、取较晚者 `KickWatermark.Latest`），按 **`KickWatermark.IsKicked`（Contracts，公式单一来源）** 判定——
命中即 `context.Fail` → 401。
接线在 `AddMixedBearerAuthentication` 内部完成（包装调用方的 configureJwt 并保留其原有 `OnTokenValidated`），
调用方无需自设；Reference 客户端无需此检查（introspection 经 SSO 的 §9.1 钩子天然生效）。

**与其他闸门的分工**：本检查覆盖"操作中的被踢用户"（下一次 API 调用即 401）；§9.2 的探测心跳覆盖"页面空闲的僵尸会话"；
两者互补，合起来"踢 → 用户被带走"的窗口 = max(下一次操作, 轮询间隔)。

**fail-open（与 SSO 钩子一致）**：缺 `sub` / `auth_time`、Redis 异常、**读取超过 300ms** 都放行——踢人是"尽快下线"的尽力语义，
不能因水位线故障让 API 整体不可用；已删的 refresh 行与被拒的门户 Cookie 仍是兜底。
这个检查在**每个 API 请求的热路径**上，所以读取带 300ms 上限（`WaitAsync`）：Redis 卡顿时每个请求最多多等 300ms 并记一条 Warning，
而不是等 StackExchange.Redis 默认的 5 秒异步超时。`auth_time` 解析失败按 null（不是 0）处理——若被当成 0 会把任何水位线都误判命中。

**漏注册 Redis 不是 fail-open**：`OnTokenValidated` 里用 `GetRequiredService` 取 `IConnectionMultiplexer` 与日志——宿主没注册就抛
`InvalidOperationException`（带令牌的第一个请求即 500，部署当天就暴露），而不是悄悄跳过检查。
一个"装了踢人校验、实际从没校验过"的服务比一个明确起不来的服务更危险。fail-open 只用于**读取**失败 / 变慢，不用于**配置**错误。

**成本**：每请求一次同库 Redis MGET（O(1)，内网 <1ms），比 reference token 方案（每请求打 SSO HTTP，§8）低一个量级，
且不需要客户端换令牌类型。前提是资源服务与 Admin 共用同一 Redis 实例与 db（MASA 全家桶满足）。

**其他服务接入（拷贝包）**：`Masa.Auth.Contracts.Admin` 没有发布到 NuGet，别的仓库"引用 Contracts"这条路走不通，
所以要拷的是下面**一组文件**，不是单个文件（只拷 `MixedBearerAuthentication.cs` 编译就过不了）：

| 拷贝的文件 | 来源（本仓库） | 作用 |
|---|---|---|
| `MixedBearerAuthentication.cs` | `src/Services/Masa.Auth.Service.Admin/Infrastructure/Auth/` | `AuthSchemes`、`TokenSchemeSelector`、`AddMixedBearerAuthentication` |
| `KickWatermarkValidator.cs` | 同上 | 读 claim、一次 MGET（300ms 上限）、命中判定 |
| `KickWatermark.cs` | `src/Contracts/Masa.Auth.Contracts.Admin/Infrastructure/Constants/` | `KeysFor` / `Latest` / `IsKicked`，只用字符串与数值 |
| `OnlineUserConsts.cs` | 同上 | 水位线键格式（`online:kicked-at:` 前缀）——**线上协议**，写入方 Admin 与所有读取方必须逐字一致 |

拷贝时**保持原命名空间**（`Masa.Auth.Contracts.Admin.Infrastructure.Constants` / `Masa.Auth.Service.Admin.Infrastructure.Auth`）：
将来换成共享包时只需删除拷贝文件，调用方不用改。拷贝文件不要本地修改——判定公式一旦与 SSO / Admin 漂移，
就会出现"探测说被踢、API 还能调"或反向的不一致。

**宿主前提**（拷过去还要满足；Program.cs 接线仍是三行：默认 scheme `Bearer` + `AddMixedBearerAuthentication`）：

| 前提 | 缺失时的表现 |
|---|---|
| 注册 `IConnectionMultiplexer`，且与 Admin 写水位线是**同一个 Redis 实例与 db**（MASA 全家桶满足） | 带 JWT 的第一个请求即 500（`GetRequiredService` 抛出，有意为之，见上） |
| `configureJwt` 里 `options.MapInboundClaims = false`（Admin 的 `Program.cs` 已设）。扩展**不强制**它：强改会让依赖 `ClaimTypes.*` 映射的存量代码静默失效 | 默认映射会把 `sub` 改名成 `ClaimTypes.NameIdentifier`，原名读不到，按 `sub` 写的"踢全部"水位线对该服务**静默失效**——没有任何报错 |
| 引包 `Duende.AspNetCore.Authentication.OAuth2Introspection`（§8 步骤 1）；`IdentityClaimConsts` 来自 `Masa.BuildingBlocks.Authentication.Identity`（Admin 靠 `_Imports.cs` 的全局 using 引入，别的项目要在 `MixedBearerAuthentication.cs` 里补 using） | 编译失败 |

第二行是三者里唯一"静默"的，所以**接入后必须做一次验证**：踢一个测试用户，拿踢前签发的旧 AT 调该服务任一受保护 API，应得 401
（对应 §5 冒烟项 18）。

**为什么先拷贝而不是共享包**：共享包需要先定归属、发布流水线与版本策略；而这组文件现在只有 Admin 一个消费者在用，
拷贝的成本可控。**后续项**：当第二个服务真的接入时，把这四个文件抽成共享包（如 `Masa.Auth.Authentication.KickWatermark`）并让 Admin 也改为引包，
消除拷贝漂移的可能；届时 SSO 的 `SsoKickWatermark` 也可改读同一个包。

**测试**：`KickWatermarkValidatorTests`（Admin.Tests，12 用例）——claims 读取（缺 `auth_time` 必须是 null 而非 0）、
MGET 键拼接、sid/sub 取较晚者、fail-open（缺 claim 不碰 Redis、Redis 异常不抛、读取永不返回时 300ms 内放行）、
以及**接线**（真实 `AddMixedBearerAuthentication` 路径注册后 `OnTokenValidated` 生效：命中 → Fail、重登/缺 claim → 放行、
宿主漏注册 Redis → 抛出而非静默跳过）。变异验证过（跳过判定失败 3 例；去掉 300ms 上限、改回静默跳过各让对应用例失败）。
共享的判定函数 `KeysFor` / `Latest` / `IsKicked` 的用例在 `Masa.Auth.Web.Sso.Tests` 的 `KickWatermarkTests`（SSO 测试工程直接引用 Contracts）。

## 10. 功能全景：在线用户维护 × 踢人 × 被踢发现

> 一页看懂三条线的数据流与判定链；细节在各节。数据链：`auth.PersistedGrant`（真相）→ Redis 水位线（时间戳摘要）→ 各端判定。

### 10.1 在线用户列表（"谁还挂着会话"）的构建逻辑

```
PersistedGrant 行                    Redis 无参与（纯 DB 查询）
  refresh_token  → 可续期 = 会话（Web 按 sid+client 分组 / App 按 sub+client）
  sso_session   → SSO 门户会话（登录时刻，不随活动刷新）
  user_consent  → 不是会话，列表不显示
粗筛（有存活行 ConsumedTime == null 的用户）→ 分组（web:{sid}:{client} / app:{sub}:{client}）→ 存活行判定（整链消费完 = 终结，不展示）
→ 复核（没有存活会话的用户剔除）→ 按存活会话的最近续期倒序 → UserSessionDto（IsPortal 标记门户行）
```

- 展示口径：**不判在线 / 离线**，有存活会话即列出；**LastRenewedAt 是续期时刻**（Web 每 AT 过期 refresh 一次；App 同），
  从未续期退化为登录时刻，只作活跃度参考与排序依据，不是实时心跳——误差上界 ≈ 客户端 AT 寿命。
- 单活 App 会话（§1 修复）：同账号同 App 客户端新登录删旧链，列表天然只一条。

### 10.2 踢人（管理员动作）的四步编排

```
KickUserAsync（OnlineUserService，四级粒度：grant > sid+client > sid > 全部，均限定 SubjectId，排除 user_consent）
  快照  按同一过滤条件先读出将被删的行（水位线要用的 sid、backchannel 的通知目标都从它来）
  ① 写 Redis 水位线（踢全部 → sub 键；踢整浏览器 → 被删行的 sid 键；TTL 30 天；单客户端/单 grant 不写）
  ② XADD auth:kick-requests（通知目标 = 被删 refresh 行按 sid 聚合的 clientId 集）
  ③ 删 auth.PersistedGrant 行（refresh_token / sso_session / reference / code；**最后一步**，按同一过滤条件删而不是按快照主键删，
     快照之后并发 refresh 新写入的行也一并清掉）
  ④ 审计 + 操作日志（失败只记日志、不阻断踢人）
幂等与崩溃：DB 与 Redis 不能放进同一事务，所以用顺序换可重试性——① ② 都是幂等的，而删行之前 DB 毫无变化，
  失败后管理员直接重试即可完整重做（重复投递的通知不会被重复消费，SSO 侧两段式租约）；
  若反过来先删行，Redis 一旦失败，重试时快照为空——sid 水位线与 backchannel 目标都无从重建。
  ③ 本身失败（极少见）时 Redis 侧已生效，重试会补删并重发通知（客户端处理重复的 logout_token 天然幂等）
```

### 10.3 被踢发现（"用户多快被带走"）的判定链

| # | 闸门 | 位置 | 覆盖场景 | 发现延迟 |
|---|---|---|---|---|
| 0 | 删 refresh 行 | Admin | AT 过期后任何续期 | AT 剩余寿命（兜底，闸门 3 的倍数器） |
| 1 | JWT 验签后查水位线 | **各资源服务**（§9.7，Admin 已接） | **操作中**（任何 API 调用） | **下一次调用即 401** |
| 2 | `IsActiveAsync` 钩子 | SSO | userinfo / introspection / `/session/status` / actor_token | 调用即失效 |
| 3 | 探测心跳 | 浏览器（Components）→ `/session/status` | **页面空闲** | ≤ 60 秒（每 60 秒一次，路由切换也触发） |
| 4 | 门户 Cookie 水位线 | SSO | 被踢浏览器的 SSO 登录态 | 下次请求拒绝 |
| — | back-channel | SSO → 有服务端的 Web 客户端 | 配置了 URI 的客户端 | 近实时（WASM 无服务端，不适用） |

**判定公式（唯一来源 `KickWatermark`，Contracts）**：令牌 `auth_time`（秒）< 水位线（毫秒折秒、向下取整）→ 被踢；
同一秒重登不算被踢；缺 `auth_time` / Redis 异常 fail-open。被踢后**重新登录的 `auth_time` 晚于水位线，自然通过**——
30 天 TTL 内无登录循环。

### 10.4 踢法 × 被带走的时效（运营承诺口径）

| 踢法 | 操作中 | 页面空闲 | 旧凭据（refresh / 门户 Cookie） |
|---|---|---|---|
| 踢全部（sub 水位线） | 下一次 API 调用 401 | ≤ 60 秒 | refresh 行已删，续期得 `invalid_grant`；门户 Cookie 被水位线拒绝（踢后重新登录得到的新凭据除外） |
| 踢整浏览器（sid 水位线） | 同上（需令牌带 sid，§9.3） | 同上 | 同上，范围限该浏览器 |
| 踢单个客户端 | **闸门 1/2/3 均不可见**（不写水位线） | 同左 | 该客户端的 refresh 行已删，续期得 `invalid_grant`；AT 寿命内收敛（§7 缩短 AT）；门户 Cookie 不受影响 |
| 踢单个 grant（App 会话） | 同上 | 同左 | 同上（仅当删的是门户行时才写 sid 水位线、拒绝该浏览器的门户 Cookie） |

### 10.5 各仓库职责（本仓库已闭环的部分 vs 协作面）

| 面 | 状态（截至 2026-11-20） |
|---|---|
| Admin 后端（列表/踢人/审计/水位线/闸门 1） | ✅ 本仓库，102 测试 |
| SSO（钩子/探测端点/refresh 回填 sid/Cookie 拒绝/登出跳转；CORS 依赖网关，见 §9.2） | ✅ 本仓库，323 测试 |
| Contracts（DTO/常量/判定公式单一来源：`KickWatermark` 的 `KeysFor` / `Latest` / `IsKicked`） | ✅ 本仓库（用例在 SSO 测试工程内） |
| Stack.Components（`SessionRevocationWatcher`：60 秒探测 + 路由切换探测 + 令牌不可用兜底） | ✅ 分支 `feat/session-revocation-watcher` 工作区已改、**未提交**；210 个 .NET 用例 + 28 个 JS 用例通过。该仓库的 CI 只构建打包、不跑测试，合并前须本地跑 `dotnet test` 与 `node --test`。**未做**（§9.2 有意取舍）：401 拦截器、多标签页去重、页签不可见时暂停 |
| auth 前端（MFE）：`IsPortal` 迁移（sso-portal → isPortal）+ 自踢识别 `OnlineUserSelfKick` | ✅ 已合入 MFE `main`（`feat/online-user-management`、`feat/online-user-self-kick`）；该仓库无对应测试工程，自踢判定经一次性脚本验证（未入库）。MFE 的 Contracts 是手工拷贝（只拷 UI 所需类型），需随本仓库的 DTO 变更同步。2026-11-23"移除在线/离线判定"已在 MFE 分支 `fix/online-user-remove-online-status` 提交（去掉"状态"列与"只看在线"开关，删 `IsOnline` / `OnlyOnline` / `DefaultOnlineThresholdMinutes`）；同日随后又移除了渠道下拉与 `Channel` 请求字段，并删掉了不再被任何代码引用的 `OnlineUserConsts` 副本（同分支工作区，**未提交**；`Masa.Auth.Web.Admin.Rcl` 编译通过） |
| 部署：网关对 `/session/status` 放行 CORS（SSO 自身 Release 下不发 CORS 头；规则须覆盖该路径，否则探测被浏览器拦截、静默失效，§9.2）/ 网关限流 / 告警排除 / 全家桶客户端 offline_access 确认 | ⚠️ 运维 |
| 其他 Masa 服务（PM/DCC/...）：拷贝闸门 1 接入 | ⚠️ 各仓库（拷贝包与宿主前提见 §9.7；`Masa.Auth.Contracts.Admin` 未发布 NuGet，要拷文件） |

**发布顺序**：SSO（`/session/status`）与网关的 CORS 放行先于或同时于新版 Components 上线。反过来也安全——
新版探测拿到 404 或被 CORS 拦截，都按"未知"放行、不会误登出，只是在 SSO 就绪前不会带走被踢的空闲页签。
其他 Masa 服务接入闸门 1 之前，它们的 JWT 仍是"AT 寿命内收敛"（§9.1 "不受益"）。

**Components 包先于 MFE 发布**：MFE 的 auth 前端（`OnlineUserSelfKick`）在编译期直接引用 Components 新增的 `SessionRevocationWatcher`，
而 Rcl 默认引用的是已发布的 `Masa.Stack.Components` 包（`0.0.*`），所以新版 Components 必须先发布，MFE 才编译得过；
本地联调用 `-p:UseLocalSkinStack=true` 指向同级的 Components 工作区。

**MFE 壳里的 `components.js`**：壳页面（`app-shell/index.html`）加载的是 MFE 仓库里提交的一份拷贝
`app-shell/public/_content/Masa.Stack.Components/js/components.js`，目前与 Components 的 HEAD 完全一致、**没有 `hasOidcUser`**
（仓库里没有自动同步它的步骤，历史上是手工提交「同步更新js文件」）。升级 Components 时必须把新版 `wwwroot/js/components.js` 一并拷过去，
否则探测每一轮都会因「找不到函数」被当作瞬时故障跳过——页面一切正常，只是不再带走被踢的空闲页签（与网关没放行 CORS 同属静默失效）。
该 `<script>` 没有 `?v=` 版本参数，同步后留意浏览器缓存。
