# 旧版模拟登录（`grant_type=impersonation`，已过时）

仅为兼容老项目保留；**新接入一律用 token-exchange，见 [sso-impersonation.md](./sso-impersonation.md)**。
相关后端代码都标了 `[Obsolete]`，老项目迁移完毕后整体删除；搜索 `LegacyImpersonationConsts` 可找全。

---

## 1. 流程

| 步骤 | 谁做 | 做什么 |
| --- | --- | --- |
| 1 | 管理后台（老版本） | `POST api/user/impersonate`，入参 `{ "userId": "<目标用户 Guid>" }`，需登录。Service.Admin 生成随机 GUID 票据，连同"操作者 / 目标用户 / 是否切回本人"缓存 **10 分钟**，返回 `{ "impersonationToken": "<票据>" }` |
| 2 | 管理后台（老版本） | 以 `?impersonationToken=<票据>` 打开目标应用 |
| 3 | 目标应用 | `POST /connect/token`：`grant_type=impersonation`、`client_id` / `client_secret`、`impersonationToken=<票据>`、`environment=<环境名，可省略>` |
| 4 | SSO | `ImpersonationGrantValidator` 调 `GET api/user/impersonate?ImpersonationToken=<票据>&Environment=<环境名>`（匿名接口）读票，签发以**目标用户**为 `sub` 的 token，`amr` 为 `impersonation` |

非"切回本人"时，token 里带 `https://masastack.com/security/identity/claims/impersonatorUserId` claim（操作者的用户 Id）；
切回本人（票据里 `isBackToImpersonator=true`）时没有。读票失败（不存在或已过期）按 `invalid_grant` 返回。

`impersonation` 不会出现在新建客户端的授权方式列表里；已持有它的存量客户端保存时原样保留。

## 2. 已知缺口（按旧实现原样保留，未加固）

1. `POST api/user/impersonate` **只要求登录**，不校验 `UserImpersonate` 权限，也不记操作日志。
2. `GET api/user/impersonate` 是**匿名**接口；票据是随机 GUID，不绑定客户端或来源。
3. 票据读取后**不会作废**，10 分钟内可重复使用。
4. 任何持有 `impersonation` 授权的客户端都能用它换 token。
5. token 有效期、是否带 `refresh_token` 按客户端配置，没有新流程"≤900 秒、无 `refresh_token`"的限制。
6. 旧版 token 没有 `act` claim（两种流程的 `amr` 都是 `impersonation`，新流程以 `act` 判定模拟态）。
   新流程的"禁止链式模拟"因此识别不到它：把它当 `actor_token` 用，会被当作目标用户本人的 token（仍要求该用户持有 `UserImpersonate`）。

## 3. 迁移到 token-exchange

| 旧版 | 新版 |
| --- | --- |
| `POST api/user/impersonate` → `impersonationToken` | `POST api/user/impersonate-token` → `accessToken` |
| `grant_type=impersonation` + 票据 | `grant_type=urn:ietf:params:oauth:grant-type:token-exchange` |
| `impersonatorUserId` claim | `act.sub` |
| 只需登录 | 需要 `UserImpersonate` 权限，并记操作日志 |

## 4. Stack.Sdks 版本

`Masa.Contrib.StackSdks.Auth` 自 `1.2.1-preview.94` 起不再提供 `UserService.ImpersonateAsync` / `GetImpersonateAsync` 及相关模型。
仍通过 SDK 调这两个接口的老项目，请把 SDK 固定在 `1.2.1-preview.93` 及以前，或直接调用上面的 HTTP 接口。
SSO 这一侧不依赖这些 SDK 成员：校验器直接用 `AddAuthClient` 注册的命名 caller，发出的请求与原 SDK 实现一致。
