# RLRS-Protocol 规范 v1.0.1

> 定稿日期：2026-12-27；补丁修订：2027-01-01（v1.0.1，向后兼容）
> 状态：正式定稿（Normative）
> 依据：`RLRS生态产品矩阵.md`（14 项生态软件、准入规则、联动规则）、`RLRS生态联动缺口清单_20261227.md`（P0 底座缺口与 12 条联动差距），并核对 `Pumice-P2P`、`Lithic`、`Breccia`、`Basalt`、`Rhyolite` 现有源码。
> 规范仓库：`RLRS-protocol/RLRS-Protocol`（RLRS-Protocol 为通信规范，不占 14 项应用编号）。

---

## 1. 范围与分工铁律

1.1 本规范定义 RLRS 生态 14 项软件之间的**语义互通**：发现广播、调用信封、心跳、能力声明、文件流转、action 集合、权限与信任。

1.2 **底座分工铁律（强制）**：
- **Pumice 只传原始字节流**：打洞、加密、发现、隧道、保活、重连；绝不解析或承载业务语义。
- **RLRS-Protocol 只定义语义**：JSON-RPC、心跳、能力声明、action、授权；**不传输业务字节流**（文件/媒体内容走 Pumice 数据通道，本协议仅交换控制消息与哈希）。
- 跨语言/跨平台共用同一套 JSON Schema；传输用 **WebSocket + JSON**，不引入 gRPC 等重框架。

1.3 **联动总纲（强制）**：生态成员之间不得以两两硬编码方式联动；所有成员仅对接 Pumice（网络）+ RLRS-Protocol（语义）两个底座。现有 Basalt→Chert、Rhyolite→Basalt、Rhyolite⇢Breccia 等点对点契约按第 12 章迁移。

1.4 **拓扑约束**：
- 第一层 单机/局域网 Mesh：本地发现（mDNS / UDP 广播）+ 能力声明平级互联，断网可用。
- 第二层 双头花跨端：`Agate → 手机 Brain → Pumice 隧道 → 桌面 Brain → 桌面应用`；Agate 不直接对外连接；手机 Brain 走云端 API 并可继承 Agate 的文件操作能力。
- 第三层 能力分层：重火力（Basalt / Breccia / Stratic / Magnetite / Rhyolite / Bedrock）全在桌面；手机端仅轻量触角（Agate / Lithic / Cobble）。

1.5 关键词：`必须 (MUST)` / `不得 (MUST NOT)` / `应当 (SHOULD)` / `可以 (MAY)` 按 RFC 2119 解释。

---

## 2. 标识与命名约定

| 项 | 格式 | 规则与示例 |
|---|---|---|
| `app_id` | `rlrs.<slug>` | 14 项固定值见 `registry/capabilities.json`；如 `rlrs.brain`、`rlrs.chert`、`rlrs.agate` |
| `device_id` | UUID v4 字符串 | 设备级稳定标识，同一设备的所有应用共享；安装时生成并持久化 |
| `instance_id` | UUID v4 字符串 | 应用进程实例标识，用于区分同机多开与重启后的旧会话 |
| `endpoint` | `{app_id, device_id, instance_id}` | 消息 `from` / `to` 的完整端点类型 |
| `capability` | `<域>.<动作>[.<子动作>]*` | 能力声明的最小单位，声明即承诺实现对应 action；如 `basalt.mountImage`、`cobble.clipboard.set` |
| `action` | 核心大写 / 业务多段点分小写 | 核心五动作 `PING`/`PONG`/`DISCOVER`/`FILE_TRANSFER`/`EXEC_COMMAND`；文件流转 `file.*`；业务 `<app>.<verb>[.<subverb>]*`，正则 `^[a-z][a-z0-9]*(\.[a-zA-Z][a-zA-Z0-9_]*)+$`（v1.0.1 起允许多段，如 `cobble.clipboard.set`；与 `$defs.action` 和 C# SDK `ActionNames` 一致） |
| `service_name` | `rlrs.<slug>` | Pumice 服务表具名服务名；Brain 汇流服务名固定 `rlrs` |

2.1 `app_id` 与命名沿革无关：旧称 Aether→Stratic、Pebble→Agate、Granite→Bedrock 等仅影响仓库名，`app_id` 一律取现名。

2.2 `Cobalt`（工作室独立化学实验室）与 `CodeDaily / 多Code`（已排除的伪联动）**不得**分配 `app_id`，不得接入本协议。

---

## 3. 传输层与分层映射

3.1 **控制面**：WebSocket（RFC 6455）+ UTF-8 JSON，端点路径 `/rlrs`，全链路共用 `schemas/rlrs-protocol-v1.schema.json`。单机内可直连 `ws://127.0.0.1:<port>/rlrs`；跨设备经 Pumice 隧道。

3.2 **Pumice 服务表对接**：房主注册 `service_name → 本机 Protocol 端口`，加入者用 `AddServiceProxy(service_name)` 挂本地代理端口。沿用 Pumice 流首字节路由：`1`=`ChanData`（默认服务）、`2`=`ChanPing`（心跳）、`3`=`ChanRoute`（具名服务，后跟 1 字节 UTF-8 长度 + 名称）；未登记服务中止码 `0x5003`，**不得**静默回退默认端口。名称长度必须 ≤ 255 字节 UTF-8。

3.3 **数据面**：文件、截图、媒体等内容经 Pumice 独立字节流（具名服务 `xfer.<transfer_id>` 或同一 QUIC 连接的独立流）传输；本协议只传 `file.offer / file.accept / file.commit / file.abort` 等元数据与 SHA-256 摘要。

3.4 **发现面**：本协议自有 `_rlrs._udp.local`（mDNS TXT）与 UDP 广播端口 `47624`（取代 Chert 自研 `CHERT-DISCOVER-1`）。Pumice 保留 `_pumice-p2p._udp.local` 仅作链路层公钥/nonce 发现，两者职责分离、互不替代。跨网段**不设 rendezvous/中继**，沿用 Pumice 握手码（`P2POffer` / `CHERT2:`）由用户自行分发（复制粘贴、聊天软件或二维码），双方互换后直接打洞；打洞失败即如实报错，不做中继兜底。

3.5 **帧与超时**：控制面单帧 ≤ 1 MiB；握手超时 10 s；心跳间隔 15 s，连续 3 次无响应判定断链；断链后由调用方按退避策略重连，并对未确认请求以相同 `id` 重试（幂等）。

3.6 **Android 方向约束**：Pumice 在 Android 上 `QuicConnectSupported=false`（dotnet/runtime#115450），只能当房主。发现广播的 `link` 字段必须声明 `can_initiate_quic` / `can_host_quic`；调度器必须把发起方向安排在具备能力的一端，两端均为 Android 时无法建立 QUIC 隧道（本协议不提供中继，需由用户自行分发握手码并改由具备发起能力的一端接入）。

---

## 4. 通用信封

所有消息必须包含 `v`、`id`、`from`；请求必须包含 `to`、`action`、`params`；响应必须包含 `id`、`status`。

### 4.1 请求
```json
{
  "v": "1.0",
  "id": "9b1f6c2e-7a44-4f0d-9d5b-0a2e6f1c3b88",
  "from": {"app_id": "rlrs.agate", "device_id": "11111111-2222-4333-8444-555555555555", "instance_id": "66666666-7777-4888-8999-aaaaaaaaaaaa"},
  "to": {"app_id": "rlrs.chert", "device_id": "11111111-2222-4333-8444-555555555555"},
  "action": "chert.installModpack",
  "params": {"transfer_id": "3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b", "name": "modpack.zip"},
  "auth": {"token": "...", "nonce": "...", "sig": "..."},
  "via": [],
  "ts": 1766800000,
  "ttl": 30
}
```
- `id`：UUID v4，全局唯一；相同 `id` 重发必须幂等返回首次响应。
- `to`：`device_id` 可省略（表示本机/当前广播域内按 `app_id` 解析）；跨设备必须填写。
- `via`：Brain 转发路径栈，每跳追加 `{app_id, device_id}`，用于审计与环路检测。
- `ttl`：请求有效期（秒），过期响应 `E_TIMEOUT`；缺省 30。

### 4.2 响应
```json
{
  "v": "1.0",
  "id": "9b1f6c2e-7a44-4f0d-9d5b-0a2e6f1c3b88",
  "status": "ok",
  "result": {},
  "error": null
}
```
`status` 取值：`ok` / `accepted` / `rejected` / `error`。

### 4.3 事件（无响应）
```json
{
  "v": "1.0", "type": "event",
  "id": "c0ffee01-1111-4222-8333-444444444444",
  "from": {"app_id": "rlrs.stratic", "device_id": "11111111-2222-4333-8444-555555555555", "instance_id": "66666666-7777-4888-8999-aaaaaaaaaaaa"},
  "action": "status.changed",
  "params": {"status": "busy"},
  "ts": 1766800000
}
```

### 4.4 错误对象与错误码
```json
{"code": "E_HASH_MISMATCH", "message": "...", "detail": {}}
```

| 错误码 | 含义 |
|---|---|
| `E_AUTH_REQUIRED` | 缺少 token 或尚未获得用户授权 |
| `E_AUTH_FAILED` | 签名/令牌/nonce 校验失败 |
| `E_FORBIDDEN` | 不在信任名单或权限级别不足 |
| `E_CAPABILITY_MISSING` | 被叫方未声明该 action 能力 |
| `E_NOT_FOUND` | 目标端点/资源/任务不存在 |
| `E_INVALID_PARAMS` | 参数缺失或类型不符 |
| `E_BUSY` | 被叫方忙，可稍后重试 |
| `E_TIMEOUT` | 请求超时（`ttl` 到期） |
| `E_TRANSFER_REJECTED` | 文件被接收方拒绝 |
| `E_HASH_MISMATCH` | 传输完成后 SHA-256 核对不一致 |
| `E_UNSUPPORTED_VERSION` | 协议主版本不兼容 |
| `E_ROUTE_NOT_FOUND` | Pumice 具名服务未登记（对应中止码 `0x5003`） |

---

## 5. 发现广播与能力声明

5.1 兼容矩阵契约的最小字段集：`{app_id, device_id, ip, port, capabilities, status}`；扩展字段见下。

```json
{
  "v": "1.0", "type": "announce",
  "id": "7d3e9a12-6b45-4c8d-9e0f-1a2b3c4d5e6f",
  "app_id": "rlrs.basalt",
  "device_id": "11111111-2222-4333-8444-555555555555", "instance_id": "66666666-7777-4888-8999-aaaaaaaaaaaa",
  "ip": "192.168.1.20", "port": 8925,
  "protocol_version": "1.0",
  "app_version": "1.9.0",
  "capabilities": ["basalt.mountImage", "basalt.extractJava8", "basalt.syncArtifact"],
  "status": "online",
  "trust_required": true,
  "link": {"can_initiate_quic": true, "can_host_quic": true},
  "ttl": 30,
  "ts": 1766800000
}
```

5.2 `status` 取值：`online` / `busy` / `degraded` / `offline`。状态变化时广播 `status.changed` 事件；Brain 据此维护在线「器官」与能力看板。

5.3 `capabilities` 必须是该实例**已实现**的 action 清单，不得预声明未实现能力（在研能力以 `pending_capabilities` 单独列出）。

5.4 广播间隔 10 s，`ttl` 到期未刷新视为 `offline`。

---

## 6. 鉴权、信任与授权

6.1 **双层身份**：
- 链路层：沿用 Pumice `X25519` 临时身份、`HKDF` 会话密钥派生（`info = chert-p2p`）、HMAC 挑战应答（`chert-p2p-auth`）、打洞包魔数 `CHP1`、ALPN `chert-p2p`、握手码前缀 `CHERT2:`；`salt = offerNonce ‖ answerNonce` 按双方公钥 `u` 字节序统一排列。
- 应用层：由 **Lithic** 负责身份签名与令牌签发，对接 `IIdentitySigner.ExportPublicDigestAsync(entryId)` 与 `SignChallengeAsync(entryId, nonce)`，以及 `IGitCredentialProvider.QueryAsync(host)`。

6.2 **握手流程**：
1. 被叫方下发 `auth.challenge`：`{nonce, device_id, issued_at, expires_at}`。
2. 主叫方通过 Lithic 对 `nonce` 签名，回送 `auth.verify`：`{entry_digest, public_digest, sig, token_request}`。
3. 被叫方验签通过后由 Lithic 签发短期 `token`：`{app_id, device_id, capabilities[], level, exp, nonce}`；后续请求携带 `auth.token`。
4. token 过期或权限变更须重新握手；nonce 一次有效，防重放。

6.3 **信任与授权**：各软件维护本地信任名单（按 `device_id` + `app_id`）；跨设备首次调用、以及全部 L2 操作，必须由用户在被叫端显式授权；未授权返回 `E_AUTH_REQUIRED`。

6.4 **Git 凭据**：`lithic.gitCredential` 仅在内存中返回 `GitCredential(username, password)`，不得写日志、不得广播、不得缓存到磁盘。

---

## 7. 心跳与核心动作

7.1 首批核心动作（强制实现）：

| 动作 | 方向 | params | result |
|---|---|---|---|
| `PING` | 任意→任意 | `{seq?: int}` | `PONG`: `{seq?, ts, status}` |
| `PONG` | 响应 | — | — |
| `DISCOVER` | 任意→广播/Brain | `{filter?: {app_id?, capabilities?}}` | `{peers: Announce[]}` |
| `FILE_TRANSFER` | 任意→任意 | 见第 8 章 | 见第 8 章 |
| `EXEC_COMMAND` | 任意→具备 `exec.*` 能力者 | `{command_id, args[], cwd?, env?}` | `{exit_code, stdout?, stderr?}` |

7.2 `EXEC_COMMAND` 不得透传任意 shell 字符串；`command_id` 必须来自被叫方预注册白名单，且经 L2 授权。

---

## 8. 文件流转

8.1 状态机（强制）：`file.offer → file.accept → 流式传输 → file.commit（哈希核对）`；任意方随时可发 `file.abort`。

```json
{"v":"1.0","id":"a1b2c3d4-0001-4000-8000-000000000001",
 "from":{"app_id":"rlrs.agate","device_id":"11111111-2222-4333-8444-555555555555"},"to":{"app_id":"rlrs.chert"},
 "action":"file.offer","params":{"transfer_id":"3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b",
 "name":"modpack.zip","size":104857600,"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855","mime":"application/zip",
 "chunk_size":262144,"direction":"push","expires_at":1766800900}}

{"v":"1.0","id":"a1b2c3d4-0002-4000-8000-000000000002",
 "from":{"app_id":"rlrs.chert","device_id":"11111111-2222-4333-8444-555555555555"},"to":{"app_id":"rlrs.agate"},
 "action":"file.accept","params":{"transfer_id":"3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b","accept":true,"offset":0}}

{"v":"1.0","id":"a1b2c3d4-0003-4000-8000-000000000003",
 "from":{"app_id":"rlrs.chert","device_id":"11111111-2222-4333-8444-555555555555"},"to":{"app_id":"rlrs.agate"},
 "action":"file.commit","params":{"transfer_id":"3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b",
 "sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855","bytes":104857600}}

{"v":"1.0","id":"a1b2c3d4-0004-4000-8000-000000000004",
 "from":{"app_id":"rlrs.chert","device_id":"11111111-2222-4333-8444-555555555555"},"to":{"app_id":"rlrs.agate"},
 "action":"file.abort","params":{"transfer_id":"3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b","reason":"user cancelled"}}
```

8.2 接收方拒绝时 `file.accept` 返回 `status="rejected"` 或错误 `E_TRANSFER_REJECTED`。

8.3 流式传输在 Pumice 数据通道进行；接收方按 `offset` 支持断点续传，完成后计算 SHA-256 与 `file.offer.sha256` 比对，不一致返回 `E_HASH_MISMATCH` 并删除临时文件。

8.4 `transfer_id` 全局唯一；`chunk_size` 默认 262144 字节；`expires_at` 超时自动释放资源。

---

## 9. 权限分级与高权限 Action

| 级别 | 覆盖内容 | 授权要求 |
|---|---|---|
| **L0** | `PING`/`PONG`/`DISCOVER`/能力查询/`status.changed` | 无需授权 |
| **L1** | 文件流转、`breccia.analyze`、挂载、转码、同步通知、右键钩子动作 | 信任名单 + 首次用户确认 |
| **L2** | `EXEC_COMMAND`、手机 Brain 预留的 `File.Delete` / `Git.Commit` / `System.Info` / `System.Tap`、剪贴板写入、Lithic 签名与凭据查询 | 信任名单 + 逐次用户授权 + Lithic 签发令牌 |

9.1 若请求 action 的级别高于 `auth.token.level`，必须返回 `E_FORBIDDEN`。

9.2 手机 Brain （`rlrs.brain` 运行在手机侧）对 L2 action 的调用须额外记录审计事件 `audit.action.executed`。

---

## 10. 业务 Action 与 12 条联动映射

完整机器可读清单见 `registry/capabilities.json`。以下为矩阵第五节 12 条联动的协议落地口径：

| # | 主叫 → 被叫 | Action | 关键 params / result | 权限 | 对应现有底座 |
|---|---|---|---|---|---|
| 1 | Agate → Chert | `chert.installModpack` | `transfer_id`,`name` → `{installed,version}` | L1 | Chert CLI `modpack` |
| 2 | Agate → Basalt | `basalt.mountImage` | `transfer_id`,`image_type`:zip\|iso\|vhdx → `{mount_path}` | L1 | Basalt 三引擎挂载 |
| 3 | Agate → Stratic | `stratic.commitPush` | `repo`,`message` → `{commit,pushed}` | L2 | 需新增远程触发入口 |
| 4 | Chert → Basalt | `basalt.extractJava8` | `vhdx`,`target` → `{java_home}` | L1 | Basalt 引擎内提取 |
| 5 | Basalt → Stratic | `stratic.syncArtifact` | `transfer_id`,`backend`:alist\|git-lfs → `{url}` | L1 | 需新增产物提交接口 |
| 6 | Stratic → Chert | `stratic.notifyChange` | `repo`,`changed_paths` → event | L0 | Stratic watcher 事件推送 |
| 7 | Magnetite → Stratic | `stratic.syncArtifact` | `transfer_id`,`transcode_meta` → `{url}` | L1 | 依赖 Magnetite 本体 |
| 8 | Basalt / Chert → Magnetite | `magnetite.transcode` | `transfer_id`,`profile` → `{output_transfer_id}` | L1 | 依赖 Magnetite 本体 |
| 9 | Cobble ← Chert | `cobble.clipboard.set` | `mime`,`transfer_id`（截图经 Pumice 到手机剪贴板） | L2 | 依赖 Cobble 本体 |
| 10 | Lithic → Pumice / Agate | `lithic.signChallenge` / `lithic.gitCredential` | `entry_id`,`nonce` / `host` → 签名 / 凭据 | L2 | `IIdentitySigner` / `IGitCredentialProvider` |
| 11 | Rhyolite → Basalt | `basalt.vhdSnapshot` | `sandbox_id`,`name` → `{vhdx_path}` | L1 | 替代硬编码 CLI 与状态文件轮询 |
| 12 | Lapidyn → Basalt / Stratic / Breccia | `basalt.mountImage` / `stratic.triggerSync` / `breccia.analyze` | `path` → 各执行结果 | L1 | 右键菜单三项生态钩子 |

10.1 Breccia 补充能力：`breccia.analyze`（对应 `--analyze <path>` / `POST /v1/analyze`）、`breccia.analyzeBatch`、`breccia.diff`、`breccia.export`、`breccia.jobsGet`；Rhyolite 放弃 `--scan <file> --json` 探测，改调 `breccia.analyze`，失败时保留本地启发式降级。

10.2 Brain 能力继承：手机 Brain 收到面向 Agate 文件操作的请求时，可追加 `via` 并以自身 `auth.token` 转发到 Agate；被叫方按 `to.app_id` 执行，响应沿 `via` 逆序返回。

10.3 Rhyolite 自有能力（`provider = rlrs.rhyolite`，同步登记于 `registry/capabilities.json` 的 `capabilities`）：

| Action | 级别 | 语义 |
|---|---|---|
| `rhyolite.listSandboxes` | L1 | 返回沙盒配置列表 |
| `rhyolite.getSandbox` | L1 | 按 `id` 查询单个沙盒（不存在返回 `E_NOT_FOUND`） |
| `rhyolite.scan` | L1 | 对 `path` 或沙盒 `id` 执行四级扫描链并返回风险结论 |
| `rhyolite.status` | L1 | 返回沙盒运行状态 |
| `rhyolite.stopSandbox` | L1 | 终止运行中的沙盒进程树 |
| `rhyolite.runSandbox` | L2 | 以 detach 模式启动沙盒；**默认关闭**，仅 `--allow-remote-run` 显式开启，未开启时返回 `E_CAPABILITY_MISSING` |

---

## 11. 版本协商与兼容性

11.1 版本号 `v` 为语义化版本主版本号字符串，当前 `"1.0"`。主版本不同返回 `E_UNSUPPORTED_VERSION`。

11.2 1.x 内新增 action、capability、可选字段必须向后兼容；接收方必须忽略未知可选字段；未知 action 返回 `E_CAPABILITY_MISSING`，**不得**猜测或降级到默认服务。

11.3 Schema 使用 JSON Schema Draft 2020-12；新增字段一律可选并带默认值定义。

---

## 12. 迁移要求（面向现有 10 个已开发软件）

| 软件 | 迁移动作 |
|---|---|
| Pumice | 补后台托盘/守护进程、NuGet 0.1.0 正式发布、跨语言绑定（Rust/Kotlin/TS）、Android 加入者方案、`IIdentitySigner` 验签、多服务表生态级注册与能力路由（跨网段不做 rendezvous/中继，沿用握手码由用户自行分发） |
| Chert | `LanPeerProtocol`（`CHERT-DISCOVER-1`）退役；GUI 解析 `--game-dir` 并注册 `chert://`；公开 `capabilities`；Linux 端接入 Pumice |
| Basalt | 移除 `%APPDATA%\Chert\gameroot.txt` 与 `chert://` 硬编码；CLI daemon 状态文件轮询改为 Protocol action + 授权令牌 |
| Breccia | `/v1/health` 的 `auth="ecosystem-pc-protocol"` 占位改为真实 token 校验；统一 `--analyze` 入口；开放 `breccia.analyze` 等能力 |
| Rhyolite | `BrecciaCliScanner` 改用 `breccia.analyze`；Phase 3 VHDX 快照改走 `basalt.vhdSnapshot`；对外声明能力 |
| Lithic | `IIdentitySigner` / `IGitCredentialProvider` 接入 Pumice、Agate 与本协议令牌签发；补 SSH 原生 ed25519 签名与 Android 端 |
| Agate | `LocalServerService` 仅保留本机静态服务定位，不作为 Pumice 节点；接入 Pumice/Protocol 与 Lithic 凭据；解决 Android 方向限制 |
| Stratic | 接入 Protocol；新增远程 `commitPush` / `syncArtifact` / `notifyChange` 入口；看板 `/api/state` 可只读复用 |
| Lapidyn | 实现 L4 生态层与三项右键钩子，声明 Protocol 客户端 |
| Geode | 本地预览服务器、开发者纯净模式完成后接入 Protocol；预留 Brain Web 面板渲染内核接口 |

---

## 13. 实施顺序（按依赖拓扑）

1. **P0 底座**：定稿本规范 + JSON Schema + C#/Rust/TS/Kotlin SDK；Pumice 补守护进程、Android 加入者方案与 Lithic 验签（跨网段沿用握手码人工分发，不做 rendezvous/中继）。
2. **P1 已有 10 个软件接入**：逐个声明 `capabilities` 与最小 action 集，优先打通 Basalt↔Chert、Rhyolite→Basalt/Breccia、Lithic→Pumice/Agate、Lapidyn 右键钩子、Stratic→Chert。
3. **P2 补齐 4 个未开发软件**：Cobble → Magnetite → Bedrock → Agate 云端文件 AI。
4. **P3 最后开发 RLRS-Brain**：通过本协议发现在线器官与能力后统一调度，实现双头花与能力继承。

---

## 附：文件索引

| 文件 | 用途 |
|---|---|
| `SPEC.md` | 本规范正文（Normative） |
| `schemas/rlrs-protocol-v1.schema.json` | 信封、发现广播、鉴权、文件流转 JSON Schema（Draft 2020-12） |
| `registry/capabilities.json` | 14 项 `app_id`、能力/action 权限级别、12 条联动映射的机器可读注册表 |
| `README.md` | 仓库导读、分层边界与实施清单 |
