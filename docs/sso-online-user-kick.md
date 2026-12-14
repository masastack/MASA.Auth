# 在线用户与踢人

**读者**：运维看第 5、9 节，接入方看第 3、6 节，评审看第 1、2、8 节。

会话事实源是 `auth.PersistedGrant` 表：客户端会话 = 未过期、未消费的 `refresh_token` 行；浏览器登录态另有 SSO 自写的 `sso_session` 门户行。
"在线用户"列表 = 仍有存活会话的用户，**不判在线 / 离线**（续期时间只是近似的活跃信号，硬判状态会误导）。
**踢人 = 写水位线 + 删行**，被踢的一方在第 3 节的检测点上发现。

---

## 1. 踢人的语义与粒度

`POST api/online-user/kick`，入参 `{ SubjectId, SessionId?, ClientId?, AllSessions }`，需要 `api.online-user.kick` 权限
（随"在线用户"页"踢下线"按钮的 `onlineUser.kick` 授予；存量库启动时会幂等补齐这些权限行）。
读接口（`GET api/online-user`、`GET api/online-user/{subjectId}/sessions`）另需 `api.online-user.view` 权限
（随页面"查看"的 `onlineUser.view` 授予）：查看与踢人分开，只查看不能踢人。

| 粒度 | 入参 | 删除 | 写入 | 不受影响 |
| --- | --- | --- | --- | --- |
| 全部 | `AllSessions: true` | 该用户全部会话行 | sub 水位线 | 踢人**之后**重新登录的会话 |
| 一个浏览器会话 | `SessionId: <sid>` | 该 sid 下全部行（含门户行） | sid 水位线 | 其它浏览器、App |
| 浏览器会话里的一个客户端 | `SessionId` + `ClientId` | 该 sid 下该客户端的行 | 单客户端撤销标记（不看时间） | 同一 sid 的门户 Cookie 与其它客户端 |
| 一个 App 登录 | `SessionId: app:…` | 该登录的 refresh_token 链 | `app:` sid 标记（无 TTL，有标记即被踢） | 同一用户的其它 App 登录与浏览器 |

- 只给 `ClientId`、`AllSessions` 与目标同时给、什么目标都不给，一律 400。
- 任何粒度都**保留 `user_consent`**：踢人只终止会话，不撤销用户的"记住授权"。
- 返回的 `RemovedGrants` 是删除的**行数**（含已消费的轮换旧行），不是会话数；为 0 不代表失败，水位线与通知照常生效。
  三个容易混淆的数字：`RemovedGrants` = 删掉的 grant 行数；`OnlineUserDto.SessionCount` = 会话组数
  （浏览器 sid 与 App 登录 `app:` sid 的去重个数，与界面「浏览器会话 (n) / App 会话 (n)」之和一致）；
  `OnlineUserDto.Sessions.Count` = 会话明细行数，同一 sid 下门户行与每个客户端各占一行，一次登录进入 N 个客户端时它是 N + 1。
  所以一次登录进 1 个客户端，会话数是 1 而不是 2。
- 编排顺序：快照 → 水位线 → 通知 SSO 发 back-channel（Redis Stream）→ 删行。DB 与 Redis 不能放进同一事务，所以用顺序换可重试性：
  失败后管理员直接重踢即可（幂等）。踢全部只删**快照里的行**，不按条件整体删，水位线之后才登录的新会话不会被误删。
- 审计只记**管理员手动强制下线**，由端点在踢人成功之后写一条（操作人和姓名取自登录上下文，写失败只记错误日志、不影响踢人）；
  编排本身（`UserKickDomainService`）不写审计，也不关心操作人。

水位线的判定（Admin 与 SSO、各资源服务共用同一份代码 `KickWatermark`）：凭证的登录时刻早于水位线即被踢。
令牌用 `auth_time`（秒，登录时刻，refresh 续期不变），门户 Cookie 用签发时刻 `IssuedUtc`。水位线不绑定任何登录态，
所以踢人之后重新登录得到的凭证天然晚于它，**不需要任何"重新绑定"，也没有"全员重登"**——升级前签发的 Cookie 和令牌继续可用，只在被踢时失效。

## 2. 触发源

| 触发 | 范围 | 踢人审计 |
| --- | --- | --- |
| 管理员在在线用户页踢人 | 任意粒度 | 写一条（操作人、姓名、范围、移除的授权记录数） |
| 停用账号（编辑用户、按账号停用接口；LDAP 同步把此前启用的账号停用） | 全部 | 不写 |
| 删除账号（管理员删除、用户自助注销） | 全部 | 不写 |
| 管理员重置密码 | 全部 | 不写 |
| 本人改密（已登录，需要旧密码） | **不踢人**（有意，见下） | — |
| 找回密码（验证码流程，匿名） | 全部 | 不写 |
| 用户退出登录 | 当前浏览器会话（见 4.3） | 不经 Admin，不写审计 |

账号变更触发的踢人是**尽力而为**：主操作（改库）已经提交，踢人失败只记告警、不回滚也不报错；会话会一直有效到过期，
管理员可在在线用户页手动重踢。

这些触发点不写踢人审计：踢人是它们的连带后果，不是一个人单独做出的决定，且 LDAP 同步、匿名找回密码本来就没有登录的操作人。
管理员发起的停用、删除、重置密码，主操作自己有审计记录。**自助注销与找回密码目前没有审计**
（`DeleteAccountCommand` 没有审计处理器；找回密码走的 `ResetPasswordOperationLogAsync` 在匿名请求下取不到操作人，不会写）；
需要的话应该在 `OperationLogCommandHandler` 里给它们补处理器，而不是在踢人服务里补。

**本人改密不动会话**（有意取舍）：这个入口要求已登录并验证了旧密码，是例行维护而不是失陷信号。
要做到"踢其它会话、保留当前会话"，不能写 sub 水位线（它会把当前会话一起作废），只能逐个 sid 写水位线，
覆盖范围还仅限于查得到会话行的登录；连当前会话一起踢又会让页面在改密后掉线。成本都高于收益，所以这条路径只改密码。
已知缺口：ASVS 7.4.3（L2）要求改密后**提供**终止其它会话的选项，这里没有提供，已签发的会话照常用到自然过期（寿命见 4.1、5.5）。
怀疑账号失陷时，用户走"找回密码"（验证码流程，全部下线），或由管理员在在线用户页"全部下线"。
以后确实要补，合适的形态是改密表单上由用户勾选的"同时退出其它设备"（前端传参、后端据此踢人），而不是后端的默认行为。

## 3. 被踢后怎么被发现

| 检测点 | 覆盖对象 | 机制 | 生效时延 |
| --- | --- | --- | --- |
| SSO 门户 Cookie | 浏览器登录态 | Cookie 校验管道比对 sid / sub 水位线与 `IssuedUtc`（毫秒精度，缺 `IssuedUtc` 按最早处理，fail-closed） | 下一次请求 |
| refresh_token 续期、授权码兑换 | 所有客户端 | 行已被删则 `invalid_grant`；水位线再兜一层 | 下一次续期（见令牌寿命） |
| SSO 令牌校验钩子 `IsActiveAsync` | `/connect/userinfo`、`/connect/introspect`、`/session/status`、token-exchange 的 `actor_token` | 只在访问令牌校验时比对水位线；缺 `sub` / `auth_time` 或 Redis 异常时放行（fail-open） | 下一次调用 |
| Admin API | JWT 访问令牌 | 混合 Bearer 校验里每请求比对水位线（读 Redis 超过 300 毫秒按失败放行）；Reference 令牌走 SSO introspection | 下一次调用即 401 |
| 空闲的 SPA 页签 | 前端 | Stack.Components 的 `SessionRevocationWatcher` 每 60 秒轮询 `GET /session/status` | ≤ 60 秒 |
| 其它 MASA 服务（PM、DCC、MC 等） | JWT 访问令牌 | **只验签名，不查水位线**，除非按第 6 节接入 | 访问令牌过期（各客户端在后台配置，框架默认 1 小时，见 5.5） |
| back-channel 登出 | 登记了 `BackChannelLogoutUri` 的客户端 | Redis Stream → SSO 发 `logout_token`；IS4 会吞掉对客户端的 HTTP 失败，重试只覆盖 SSO 自身故障 | 尽力而为 |

种子 UI 客户端**不登记** back-channel / front-channel 地址（前端是静态站点，没有可接收的路由），所以页签掉线靠 `/session/status` 探测，不要依赖 back-channel。
App（token-only，`offline_access`）被踢后，刷新得 `invalid_grant`，调用 Auth Admin API 得 401；未接入第 6 节的服务上，已签发的访问令牌要到过期才失效。

**`GET /session/status`**（路径是与 Stack.Components 之间的跨仓库契约，改路径必须两边一起改）：请求头 `Authorization: Bearer <access_token>`，
只回答"调用方自己的令牌是否仍有效"，不接收 sub / sid 参数。依赖链最短（JWT 验签 + 一次 Redis 读，**零 Admin 调用**），响应均带 `Cache-Control: no-store`。

| 状态 | 响应体 | 含义 |
| --- | --- | --- |
| 200 | `{"active":true}` | 令牌有效，会话未被踢 |
| 200 | `{"active":false,"error":"invalid_token"}` | 被踢、验签失败、客户端被禁用、垃圾令牌 |
| 200 | `{"active":false,"error":"expired_token"}` | 访问令牌已过期，**不等于被踢**，前端忽略 |
| 400 | `{"active":false,"error":"invalid_request"}` | 没带、或格式不对的 `Authorization: Bearer` |

验证结果一律 200 而不用 401：跨域脚本要能读到响应体。前端只在 `200 + active:false + invalid_token` 时本地登出；网络错误、5xx、400、CORS 失败、超时都不当被踢。
IS4 的令牌校验沿用 5 分钟 ClockSkew：访问令牌过期后最多 5 分钟内探测仍返回 `active:true`。

**App 端处理约定**（写进 App 开发文档）：

1. 调 API 得 401（访问令牌过期，或会话已被终结）→ 先刷新一次并重放原请求；刷新得 `invalid_grant` → 清空本地票据、回登录页，**不要重试**。放在统一的 HTTP 拦截器里做，业务代码不各自处理 401。
2. `invalid_grant` 就是"会话已终结"：被踢、被同一客户端上的新登录顶掉（单活）、refresh_token 过期、账号被停用或被重置密码，IS4 都不带原因，客户端区分不了也不必区分，统一提示"登录已失效，请重新登录"。
3. refresh_token 是一次性的：每次刷新返回新值，必须**原子替换**本地保存的票据；同一时刻只放一个刷新请求在途（后到的会拿到 `invalid_grant`，把正常用户误登出）；
   刷新响应丢失后用旧值重试同样得 `invalid_grant`，不要反复重试。
4. 从后台回到前台时检查访问令牌剩余寿命，不足就刷新一次：被踢的用户一回来就能发现，而不是等第一个业务请求 401。

## 4. 会话策略

### 4.1 超时（ASVS 7.1.1）

| 凭证 | 默认 | 怎么改 |
| --- | --- | --- |
| SSO Cookie，勾选"记住我"（登录页默认勾选） | 固定 30 天，到点失效，**没有空闲超时** | 代码常量 `OnlineUserConsts.SsoCookieMaxLifetime` |
| SSO Cookie，未勾选 | 浏览器会话 Cookie（关浏览器即失效），票据最长 10 小时（IS4 默认），同样不滑动 | — |
| 门户会话行 `sso_session` | 与 Cookie 最长寿命一致 | 同上 |
| 访问令牌 | 后台按客户端配置；框架默认 3600 秒（1 小时） | 后台"客户端"页，建议值见 5.5 |
| refresh_token | 后台按客户端配置；框架默认：绝对 30 天、无空闲超时 | 后台"客户端"页，建议值见 5.5 |

**偏离说明**：SSO Cookie 没有空闲超时，且"记住我"默认勾选、长达 30 天，这比 NIST SP 800-63B 对重新认证的要求宽松，是有意取舍：
SSO 是内部企业登录入口，令牌寿命可以在后台按客户端收紧（建议值见 5.5，例如访问令牌 10–15 分钟、refresh_token 不活动 8–24 小时即失效），
并且账号停用、管理员重置 / 找回密码、退出登录会即时终止会话，管理员也可随时踢人。需要更严时改小 `SsoCookieMaxLifetime` 常量（会同时收紧门户行寿命与水位线 TTL 下限），或取消勾选"记住我"。

#### 4.1.1 两类寿命：全域一个值 vs 每客户端一个值

上表里混着两类**来源与粒度都不同**的寿命，不要把它们当成同一件事的两种写法：

| | 粒度 | 存在哪 | 谁改 |
| --- | --- | --- | --- |
| 门户 Cookie 寿命（= 门户行寿命 = 水位线 TTL 下限） | **整个 SSO 域一个** | 代码常量 `OnlineUserConsts.SsoCookieMaxLifetime` | 改代码，重发两个服务 |
| 访问令牌 / refresh_token 寿命 | 每个客户端一个 | 库 `auth.Client`，后台"客户端"页 | 管理员随时改，下次签发即生效 |
| `Client.UserSsoLifetime` | 每个客户端一个 | 同上 | 同上 |

**为什么门户 Cookie 不能按客户端配。** 整个 SSO 域只有一个门户 Cookie（IS4 的 `idsrv`），登录的那一刻就签好了，
之后被所有客户端共用。授权请求里虽然拿得到 `request.Client`，但那时 Cookie 早已签发、且同时服务 N 个客户端，
没法按客户端给不同的到期时间——这正是 IS4 把 `UserSsoLifetime` 设计成"authorize 时检查"而非"Cookie 到期时间"的原因。

**`UserSsoLifetime` 到底做什么**（IS4 4.1.2 `AuthorizeInteractionResponseGenerator.ProcessLoginAsync`）：
客户端发起授权请求时，IS4 拿 Cookie 里的 `auth_time`（上次交互式认证时刻）与当前时刻相减，超过这个秒数就返回
`IsLogin = true` → 跳登录页要求**重新输密码**。Cookie 本身仍在有效期内，只是这次授权不再静默通过。
所以两者是叠加关系：`UserSsoLifetime` 早于 30 天时，用户会在会话中途被要求重登一次；没配则一直静默到 Cookie 到期。

**为什么不是配置项。** 这个值要同时喂给 SSO（签 Cookie、写门户行、写登出水位线）和 Admin（算踢人水位线 TTL 的下限），
而这是两个进程：配成两份，就必然有一天对不上，对不上的后果是"水位线先过期 → 被踢的 Cookie 复活"。
放进 Contracts 的常量，两个进程引用同一份代码，这个错误在结构上就不可能发生（代价是改它要重发两个服务）。

### 4.2 并发（ASVS 7.1.2）

- **浏览器**：不限数量，每次登录一个 sid，彼此独立。
- **App**（token-only 授权：password、phone_code、email_code、ldap、third_party 等，带 `offline_access`）：同一用户在同一客户端上**单活**，
  新登录删掉上一次登录的整条续期链，旧 App 的刷新得 `invalid_grant`。
- 不参与单活：浏览器 code / device 流，以及两种管理员模拟（token-exchange、旧版 `impersonation`）——模拟签发的 subject 是被模拟者，
  但不是被模拟者自己的登录，不能顶掉对方真实的 App 会话。

### 4.3 退出登录与联合会话（ASVS 7.1.3）

SSO 是联合会话的中心：各应用的令牌都由它签发，它决定终止与重新认证。退出登录的语义：

- `GET /Logout` 带登录态直接登出，但**拒绝 `Sec-Fetch-Site: cross-site` 的跨站导航**（Fetch Metadata）——否则任何站点放链接 / 图片 / iframe
  就能强制登出用户（ASVS 10.6.2）。`none`（地址栏 / 书签）、`same-origin`、`same-site` 与头缺失（2019 年前的老浏览器，退化为旧行为）放行；
  首页 / 菜单退出、`/connect/endsession` 经 `/account/logout` 页发起的跳转都是本站页面上的同源导航，不受影响。
- 登出时终止**这个浏览器会话**（sid 粒度）：先写 sid 水位线，再删该 sid 下的全部 grant（`user_consent` 除外），最后清 Cookie。
  同一浏览器里其它页签、其它应用手里的令牌随之失效（探测心跳 ≤ 60 秒，Admin API 下一次调用）；同一用户在其它设备、其它浏览器的会话不受影响。
- 每一步尽力而为，失败只记日志，不阻断登出。

## 5. 运维前提（上线前逐项确认）

### 5.1 网关放行 `/session/status` 的 CORS

SSO 在 Release 下**不发任何 CORS 头**（`Program.cs` 里的 CORS 只在 `#if DEBUG`），跨域放行靠网关 / Ingress。
`/session/status` 有意不在 `/connect/` 下，**按 `/connect/*` 配的网关规则不会命中它**。没有 CORS 头时浏览器拦截响应，探测落入"未知"——
不报错，只是被踢的空闲页签永远不会被带走。对每个会用到探测的 UI 来源（PM、DCC、MC、Auth UI……）各验一次：

```bash
curl -i -X OPTIONS "https://<sso>/session/status" \
  -H "Origin: https://<ui-origin>" \
  -H "Access-Control-Request-Method: GET" \
  -H "Access-Control-Request-Headers: authorization"
```

- [ ] 状态 200 或 204；
- [ ] 响应头 `Access-Control-Allow-Origin` 是该来源（探测不带 Cookie，`*` 也可以）；
- [ ] `Access-Control-Allow-Headers` 含 `authorization`；
- [ ] 建议带 `Access-Control-Max-Age: 600`：探测每 60 秒一次且带 `Authorization`（非简单请求），没有它 Chrome 只缓存预检 5 秒，每次探测都是 OPTIONS + GET 两个请求；
- [ ] 带有效访问令牌和 `Origin` 发真实 GET：响应同样带 `Access-Control-Allow-Origin`，正文 `{"active":true}`，`Cache-Control: no-store`。

### 5.2 Redis

水位线、back-channel 通知流都在 Redis 里，Admin 写，SSO 与各资源服务读——必须是**同一个 Redis、同一个库**。

| 键 | 值 | TTL |
| --- | --- | --- |
| `online:kicked-at:sub:{sub}` | unix 毫秒（踢全部） | 水位线 TTL（5.3） |
| `online:kicked-at:sid:{sid}` | unix 毫秒（踢浏览器会话、用户退出、踢 App 登录） | 浏览器 sid：水位线 TTL（5.3）；`app:` sid：无 |
| `online:kicked-at:client:{…}` | unix 毫秒（踢会话里的单个客户端） | 水位线 TTL（5.3） |
| `auth:kick-requests`（Stream，消费组 `sso`） | back-channel 通知，近似保留 1 万条 | — |

- 开 **AOF**（`appendonly yes`，`appendfsync everysec`）。水位线丢失后，被踢浏览器的旧 Cookie 在剩余寿命内（最长 30 天）重新生效。
  已删的 refresh_token 行不会复活，但 Cookie 会。
- 淘汰策略用 `noeviction`。**绝不能是 `allkeys-*`**（会驱逐无 TTL 的 `app:` 水位线）；`volatile-*` 只驱逐带 TTL 的键，而水位线恰恰带 TTL，
  仍然可能被驱逐，必须留足内存并监控 `evicted_keys`。

### 5.3 时钟与水位线 TTL

- **Admin 与 SSO 的时钟必须 NTP 同步**：水位线用 Admin 的时钟写，与 SSO 签发的 `auth_time` / `IssuedUtc` 比较。
  Admin 时钟偏快会把踢人后刚重登的会话误判为被踢，偏慢则让踢人前签发的会话漏网。
- 水位线 TTL 必须**不小于最长会话寿命**，否则水位线先过期，被踢的旧凭证会重新生效。Admin 每次踢人时现算：
  取 Cookie 寿命（`OnlineUserConsts.SsoCookieMaxLifetime`，30 天）与库里"已启用且允许 `offline_access`"的客户端 refresh_token 最大绝对寿命中较大的一个；
  只要有"滑动 + 绝对寿命 0"的客户端（IS4 里这样的 refresh_token 永不过期），水位线就不设 TTL。
  客户端的寿命在后台"客户端"页随时可改，不需要同步改任何配置，下一次踢人就按新值算。
- 用户自己退出登录写的 sid 水位线只用 Cookie 寿命，不追踪客户端的 refresh_token 寿命。只有"客户端绝对寿命大于 Cookie 寿命，
  且退出的同一时刻另一个页签恰好在续期"这种竞态下，旧续期行才可能在水位线过期后复活，而且那是用户自己的会话；
  Admin 的安全类踢人（停用、重置密码、"全部下线"等）按库取最大值，不受影响。
- **Cookie 寿命是代码常量，不是配置**（`OnlineUserConsts.SsoCookieMaxLifetime`）：Admin 与 SSO 引用同一份 Contracts 代码，
  不存在"两边配成一致"这种运维要求。改它要同时重发两个服务，这是有意的——它是全域单值，配成两份必然有一天对不上。
  按用户 / 客户端收紧会话请用客户端自己的 `UserSsoLifetime`（authorize 时强制重登）与令牌寿命，见 5.5。

### 5.4 配置项一览

环境变量里用 `__` 代替 `:`；数组写 `__0`、`__1`，或写成逗号 / 分号分隔的一行。

| 配置键 | 谁读 | 默认 | 说明 |
| --- | --- | --- | --- |
| `ForwardedHeaders:KnownProxies` / `KnownNetworks` / `ForwardLimit` | SSO | 回环 + 私网段 / 1 | 登录 IP 的来源，见第 7 节 |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | SSO 宿主 | 未设 | 设为 `true` 时由宿主处理转发头，SSO 不再自己加 |
| `IdentityServer:IntrospectionClientId` / `IntrospectionClientSecret` / `IntrospectionCacheSeconds` | 各资源服务（DCC / 配置） | 未配则关闭 / 0 | Reference 令牌的 introspection，见第 6 节 |

### 5.5 令牌寿命的建议值

其它 MASA 服务本地验 JWT，被踢后要到访问令牌过期才生效，这是行业常态（Keycloak 同样如此），**缩短访问令牌是唯一的低成本杠杆**。

令牌寿命是每个客户端自己的配置，存在库里，由管理员在后台"客户端"页逐个调整；代码既不设置、也不检查这些值，新建的客户端沿用框架默认。建议值：

| 项 | 建议 | 框架默认 |
| --- | --- | --- |
| 访问令牌 `AccessTokenLifetime` | 10–15 分钟 | 3600 秒（1 小时） |
| `RefreshTokenExpiration` | 滑动（Sliding） | 绝对（Absolute） |
| 滑动寿命 `SlidingRefreshTokenLifetime` | 8–24 小时（=空闲超时） | 15 天（绝对模式下不生效） |
| 绝对寿命 `AbsoluteRefreshTokenLifetime` | 保留一个有限值；滑动模式下设成 0 表示永不过期，水位线也就不设 TTL（5.3） | 30 天 |

## 6. 其它 MASA 服务如何接入踢人校验

要让某个服务做到"被踢后下一次调用即 401"，把 Admin 的混合 Bearer 校验接过去（Admin 是参考实现）：

1. 复制 `Infrastructure/Auth/MixedBearerAuthentication.cs` 和 `KickWatermarkValidator.cs`，引用 Contracts 里的 `KickWatermark` / `OnlineUserConsts`；
2. 宿主注册 `IConnectionMultiplexer`，连 Admin 写水位线的**同一个 Redis**（缺失是配置错误，第一次校验就会报错，不会静默跳过）；
3. JwtBearer 设 `MapInboundClaims = false`，让 `sub` / `sid` / `auth_time` 保持原名；
4. 用 `AddMixedBearerAuthentication(...)` 替换原来的 `AddJwtBearer`（水位线检查包装在 jwt scheme 的 options 委托里，不要在调用方自己设 `Events`，否则拷贝接入时会漏掉）；
5. 只有 **Reference 令牌**（客户端 `AccessTokenType=Reference`）的客户端才需要 introspection：配 `IdentityServer:IntrospectionClientId` / `IntrospectionClientSecret`
   （= auth ApiResource 名称 / 它的 `SharedSecret`）。不配则只启用 JWT + 水位线，行为与接入前一致，可以先合代码、后配密钥。
   `IntrospectionCacheSeconds` 默认 0（每请求问 SSO，删行后立即 401），调大会把踢人生效窗口变成 ≤ 该秒数。

水位线读取失败或超过 300 毫秒按放行处理：踢人是"尽快下线"的尽力语义，不能因为 Redis 抖动让 API 整体不可用。

## 7. 登录 IP 与可见范围

会话明细（`GET api/online-user`、`GET api/online-user/{subjectId}/sessions`）里的 `LoginIp` 是**登录时刻**的来源 IP：

- **存储**：不改表结构，追加进 `auth.PersistedGrant.Description`（`nvarchar(200)`），格式 `masa-device:{设备标签}|{ip}`，没有可识别标签时为 `masa-device:|{ip}`；
  最坏情况约 130 个字符。升级前落库的行只有标签、没有 IP，`LoginIp` 为 null，标签照常显示。
- **写入点**：门户行（浏览器登录）和 `app:` 会话的 refresh_token 行（token-only 登录）；Web 客户端的会话沿用同 sid 门户行的设备与 IP。
  refresh_token 续期沿用同一份 `Description`，**不更新** IP；会话行删除（退出、踢人、过期清理）后随之消失，不另行留存。
  token-exchange、域身份断言、旧版模拟不分配 `app:` 会话（这些客户端按约定关闭 `offline_access`，没有 refresh_token 行），不产生设备 / IP 记录；
  如果有客户端在"后端代用户换 token"的流程里开着 `offline_access`，记录的会是**那个后端服务的地址**，而不是最终用户的。
- **真实客户端地址**：SSO 在网关 / Ingress 之后时，`RemoteIpAddress` 是代理地址。SSO 在管线最前面只转发 `X-Forwarded-For`
  （不碰 scheme / host，避免影响 IS4 的 issuer 与跳转），`ForwardLimit` 默认 1（只采信最靠近 SSO 的那一跳）。可信代理读配置：
  不配时信任回环和私网段（127.0.0.0/8、::1、10.0.0.0/8、172.16.0.0/12、192.168.0.0/16、fc00::/7）；配了任意一个列表就**只信任配置的**
  （要保留回环请自己写进去）。网段的基地址不能带主机位，配置有误服务启动失败。设置了 `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` 时宿主已处理，SSO 不再重复——
  但这个开关信任**任意来源**的转发头（并同时转发 `X-Forwarded-Proto`），SSO 一旦能被直连，登录 IP 就可以被伪造；能不用就不用，改用上面的配置。

  ```
  ForwardedHeaders__KnownProxies=10.1.2.3,10.1.2.4
  ForwardedHeaders__KnownNetworks=10.1.0.0/16
  ForwardedHeaders__ForwardLimit=2        # CDN + Ingress 等多级可信代理时调大
  ```

- **前提**：网关必须**追加或覆盖** `X-Forwarded-For`，不能原样透传客户端自带的头，否则最靠近 SSO 的那个值就是客户端伪造的。
  网关没有转发该头时，记录的是网关地址（不出错，只是没有价值），这时先改网关配置。
  默认信任私网段意味着：只要网关在私网，而且透传了客户端伪造的头，登录 IP 就可以被伪造——**生产环境请把可信代理收窄成网关的真实地址**。
- **Diagnostics 页面**：它的"仅本机访问"判断读的也是 `RemoteIpAddress`，启用后按真实来源地址判断；网关正确追加或覆盖该头时只会更严，
  网关透传伪造头时同样可被绕过（该页面需要登录，只展示当前用户自己的登录信息）。
- **可见范围**：在线用户列表与会话接口都要求"查看在线用户"权限 `api.online-user.view`（随"在线用户"页"查看"按钮的
  `onlineUser.view` 授予，与踢人的 `onlineUser.kick` 分开；存量库启动时同样幂等补齐）。`LoginIp` 和设备、客户端明细
  只有被授予该权限的用户能读到；IP 属于个人信息，授予范围仍需知会数据合规。
- **前端**：本仓库没有在线用户页面，只提供接口字段。展示在 MASA Stack 管理后台前端（`masa.stack.mfe` 仓库 `src/MASA.Auth` 的
  `OnlineUserSessionsDialog`）：浏览器会话的分组头和 App 行各显示一次，没有记录 IP 的会话不显示这一项。
  那边的 `UserSessionDto` 是手工副本，`LoginIp` 这类字段要和本仓库保持同步。

## 8. 取舍与已知限制

- **水位线按时间比较，不绑定登录态**：没有"登录代数"之类的额外 claim，踢人之后重新登录自然通过，对升级前签发的凭证也生效（它们都带 `auth_time`）。
  代价是对时钟和 TTL 有要求（5.3）。
- **`auth_time` 只到秒**：水位线折算成秒（向下取整）后比较，踢人**同一秒内**重新登录按"未被踢"处理——宁可放过这个极小的窗口，也不误伤刚重登的用户。
  门户 Cookie 用毫秒精度的 `IssuedUtc`，没有这个窗口；`app:` 会话与单客户端撤销不看时间，也没有。
- **读 Redis 失败一律 fail-open，Cookie 侧 fail-closed 只剩一种情况**：令牌缺 `auth_time`、或任一检查点（令牌校验、授权码 / refresh 兑换、
  authorize 的单客户端撤销、门户 Cookie）读 Redis 失败或超过 300 毫秒时放行（误拒的代价是业务中断，已删的 refresh 行仍是兜底）；
  Cookie 在**读得到水位线**但无法判定签发时刻时只要存在水位线就拒绝（代价只是重登一次）。
- **活跃时间只是近似**：最近续期 = 已消费旧行的最大消费时刻，误差上界约等于访问令牌寿命；`RefreshTokenUsage=ReUse` 的客户端不轮换，
  纯门户用户没有 `offline_access`，两者都只有登录时刻。
- **其它服务的收敛时间 = 访问令牌寿命**（第 6 节；未接入的服务）。
- **没有服务端会话表**：IS4 4.x 没有，三类 Redis 标记（sub、sid、client）是它的代价，可接受。
- **本人改密不终止任何会话**（有意取舍，见第 2 节）：被盗用的会话在用户自己改密之后仍可用到自然过期（访问令牌寿命按客户端配置，框架默认 1 小时；
  refresh_token 与门户 Cookie 的寿命见 4.1）。需要立刻收回时用找回密码或管理员"全部下线"，它们写 sub 水位线，覆盖该用户的全部旧登录。
- **登出的跨站防护依赖 Fetch Metadata**：`same-site` 内的其它站点仍可强制登出（内部信任边界，MASA 各服务共用注册域）；
  2019 年前不支持 `Sec-Fetch-Site` 的浏览器不带这个头，按放行处理，退化为旧行为（GET 可直接登出）。

## 9. 发布前验证清单

自动化测试（`Masa.Auth.Service.Admin.Tests`、`Masa.Auth.Web.Sso.Tests`、`Masa.Auth.EntityFrameworkCore.Tests`）覆盖了水位线判定、四种粒度、触发点、
退出登录、登录 IP 的编码与解析、转发头配置、会话寿命常量与水位线 TTL 的推导。下面这些必须在真实环境（网关、Redis、存量库）里手工验证，**结果记在 PR 描述里**：

- [ ] 存量库里内置 `admin` 调踢人接口返回 200（权限行已补齐）。
- [ ] 一个页签登录管理后台，另一人对该用户"全部下线"、停用账号或重置其密码，页签在 60 秒内回登录页；DevTools 里 `/session/status` 返回 `{"active":false,"error":"invalid_token"}`。
- [ ] App 用 `grant_type=password` 加 `offline_access` 取令牌，账号被停用或被踢后刷新得 `invalid_grant`，调用 Auth Admin API 得 401。
- [ ] 同一浏览器两个页签，一个页签退出，另一个在 60 秒内掉线；带登录态直接访问 `/Logout` 直接登出；用 `Sec-Fetch-Site: cross-site` 头构造的请求不登出（仍留在登录态）。
- [ ] 本人改密不动会话：用户在浏览器 A 改密后，A 和该用户在浏览器 B 的页签都保持登录（有意，见第 2 节）；
  走"找回密码"（验证码流程）改密后，两边都在 60 秒内掉线。
- [ ] 四种粒度各验一次，确认不误伤其它会话（尤其：踢一个客户端后同 sid 的门户 Cookie 仍有效；踢一个 App 登录后其它 App 登录与浏览器不受影响）。
- [ ] 网关预检（5.1）返回正确的 CORS 头。
- [ ] 升级演练：升级前签发的 Cookie 和令牌在新版本下仍可用；对该用户踢全部后，这些旧会话立刻失效；踢全部之后同一用户重新登录的会话（含 `app:` 会话）不被误判。
- [ ] 登录 IP：经网关登录后，会话明细里的 `LoginIp` 是真实客户端地址而不是网关地址；请求里带伪造的 `X-Forwarded-For` 登录，记录的仍是真实地址；
  `Diagnostics` 页面经网关访问仍打不开。
- [ ] Redis：`appendonly yes`，`maxmemory-policy` 为 `noeviction`；两边时钟已同步。

## 10. 可选：存量数据修复

旧版种子给 UI 客户端写过指向不存在路由的登出地址（`{ui}/account/frontchannellogout`、`{ui}/account/backchannellogout`，前端是静态站点，接收不了）。
填了只会让 IS4 去 POST 一个不存在的地址，并在登出页渲染一个 404 的 iframe。新种子已经不再写；存量库想清理，先核对再改（两列都是非空列，清成空串）：

```sql
SELECT ClientId, FrontChannelLogoutUri, BackChannelLogoutUri FROM auth.Client
WHERE FrontChannelLogoutUri LIKE '%/account/frontchannellogout' OR BackChannelLogoutUri LIKE '%/account/backchannellogout';

UPDATE auth.Client
SET FrontChannelLogoutUri = CASE WHEN FrontChannelLogoutUri LIKE '%/account/frontchannellogout' THEN '' ELSE FrontChannelLogoutUri END,
    BackChannelLogoutUri  = CASE WHEN BackChannelLogoutUri  LIKE '%/account/backchannellogout'  THEN '' ELSE BackChannelLogoutUri  END
WHERE FrontChannelLogoutUri LIKE '%/account/frontchannellogout' OR BackChannelLogoutUri LIKE '%/account/backchannellogout';
```

PostgreSQL 请改成 `"auth"."Client"` 和带引号的列名。确实有服务端接收 back-channel 的客户端不要动。

直接改库之后，SSO 读的仍是 Redis 里的 OIDC 缓存，需要三选一让它生效：重启 Admin（启动时会按库重新同步）、
调用 `POST api/sso/client/SyncOidc`（需登录），或等每天 00:00 的 `SyncOidcRedisJob`。
