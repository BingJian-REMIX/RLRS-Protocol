# RLRS-Protocol

RLRS 生态 14 项软件的统一通信语义规范（通信规范，不占应用编号）。

> v1.0.1 · 2026-12-27 定稿 / 2027-01-01 补丁（多段点分 action，`Rlrs.Protocol` SDK 1.0.1）· 依据 `RLRS生态产品矩阵.md` 与 `RLRS生态联动缺口清单_20261227.md`

## 分层边界

| 层 | 职责 | 不得越界 |
|---|---|---|
| Pumice | 打洞、加密、发现、隧道、保活、重连；只传原始字节流 | 不解析业务语义 |
| RLRS-Protocol | JSON-RPC、心跳、能力声明、action、文件流转控制与授权 | 不传业务字节流 |
| 生态应用 | 声明 `capabilities`，实现最小 action 集 | 不做两两硬编码联动 |

- 传输：WebSocket + JSON，跨语言共用 `schemas/rlrs-protocol-v1.schema.json`（Draft 2020-12）。
- 发现：`_rlrs._udp.local` + UDP 47624 能力广播；Pumice 的 `_pumice-p2p._udp.local` 仅作链路层发现。
- 鉴权：链路层 Pumice X25519/HKDF/HMAC；应用层 Lithic 签名与令牌签发。

## 文件索引

- `SPEC.md` — 规范正文（范围、信封、发现、鉴权、文件流转、action、权限、迁移）
- `schemas/rlrs-protocol-v1.schema.json` — 统一 JSON Schema
- `registry/capabilities.json` — 14 项 `app_id`、能力权限表（含 Breccia / Lithic / Rhyolite / Cobble 等已实现或接入中 provider 的 `*.` action，含多段 `cobble.clipboard.set`）、12 条联动映射、错误码
- `dotnet/` — **C# SDK v1.0.1**（`Rlrs.Protocol`：信封、能力注册表、授权、文件流转状态机、WebSocket `/rlrs` 控制面、UDP 47624 发现、Pumice 守护进程桥接；22 项测试 + 双守护进程 E2E 探针），详见 `dotnet/README.md`

## 实施顺序

1. **P0 底座（C# 与字节流链路已落地，剩余跨语言/平台项）**：C# SDK 已就绪；Rust / TS / Kotlin SDK 待补；Pumice 守护进程 v0.2.2 已具备 `rlrs`/`rlrs.<app_id>`/`xfer.<uuid>` 服务路由、自动重连、断线重挂与具名服务代理；Lithic 侧 Ed25519 令牌权威与 `Lithic.Client` 已就绪（待 Pumice/Agate 生产代码切换引用）；仍待 Android 加入者方案、Pumice 托盘与跨语言绑定（跨网段沿用握手码人工分发，不做 rendezvous/中继）。
2. **P1 已有 10 个软件接入**：Basalt↔Chert、Rhyolite→Basalt/Breccia、Lithic→Pumice/Agate、Lapidyn 右键钩子、Stratic→Chert 优先。
3. **P2 补齐 4 个缺失软件**：Cobble → Magnetite → Bedrock → Agate 云端文件 AI。
4. **P3**：最后开发 RLRS-Brain，经本协议发现在线器官与能力后统一调度。
