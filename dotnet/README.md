# Rlrs.Protocol C# SDK（v1.0.1）

RLRS-Protocol v1.0.1 的官方 C# 实现，`net10.0`、零外部 NuGet 依赖（仅 BCL），与 `Pumice.P2P` / `pumice-daemon` 配套。v1.0.1 补丁：action 正则支持多段点分业务动作（如 `cobble.clipboard.set`），与 JSON Schema 和 SPEC §2 同步。

**分层铁律**：本 SDK 只处理语义（信封、能力声明、授权、文件流转元数据、发现广播）；文件/媒体字节流由 Pumice 数据面 `xfer.<transfer_id>` 承载，本 SDK 绝不搬运业务字节流。

## 工程结构

| 项目 | 说明 |
|---|---|
| `src/Rlrs.Protocol` | SDK 主库，随程序集内嵌 `registry/capabilities.json` |
| `tests/Rlrs.Protocol.Tests` | 22 项单元与真实 WebSocket / UDP 回环测试 |
| `tools/RlrsE2E` | 双 `pumice-daemon` + SDK 真实 QUIC 隧道端到端探针 |

## 核心 API

| 类型 | 职责 |
|---|---|
| `ProtocolMessage` / `Endpoint` / `AuthInfo` / `LinkCapability` | SPEC §4/§5 信封、发现广播与响应模型；`ProtocolJson.Options` 使用 snake_case、忽略 null、忽略未知可选字段 |
| `AppIds` / `ActionNames` / `ErrorCodes` | 14 项 `app_id`、action 正则、12 个规范错误码 |
| `CapabilityRegistry.Default` | 从内嵌注册表查询 action 权限级别（L0/L1/L2）、能力提供者、12 条联动映射 |
| `DefaultTokenAuthority` / `TrustPolicy` / `RequestAuthorizer` | Lithic 令牌签发验签（HMAC-SHA256）、challenge nonce 防重放、信任名单、L1 首次确认/L2 逐次授权、TTL/目标/能力/级别校验 |
| `FileTransferManager` / `FileTransferSession` | `file.offer → file.accept → 流式传输 → file.commit` 状态机、SHA-256 核对（`E_HASH_MISMATCH`）、过期回收 |
| `RlrsServer` / `RlrsClient` / `ServerSession` | WebSocket `/rlrs` 控制面；心跳 15s×3、1 MiB 帧上限、按 `id` 幂等、PING/DISCOVER 内置 |
| `PeerDirectory` / `DiscoveryBeacon` | `_rlrs._udp.local` mDNS TXT 记录与 UDP 47624 广播、10s 间隔、TTL 30s 过期、忽略自身广播 |
| `PumiceBridge` | `pumice-daemon` loopback 控制面桥接：注册 `rlrs`/`rlrs.<app_id>`/`xfer.<uuid>`、挂具名服务代理、握手码与链路管理 |

## 快速上手

```csharp
using Rlrs.Protocol;

string deviceId = "11111111-2222-4333-8444-555555555555";
var me = new Endpoint(AppIds.Chert, deviceId, Guid.NewGuid().ToString("D"));
var basalt = new Endpoint(AppIds.Basalt, deviceId);

// 服务端（Basalt）：声明能力 + 授权策略 + 注册 action handler
var tokens = new DefaultTokenAuthority();
var trust = new TrustPolicy(new MyUserConsent());
trust.Trust(AppIds.Chert, deviceId);
await using var server = new RlrsServer(basalt, ["basalt.mountImage"], new RequestAuthorizer(tokens, trust));
server.RequestReceived += (msg, session) =>
{
    if (msg.Action == "basalt.mountImage")
        return Task.FromResult<(string, object?, ProtocolError?)>(
            (ResponseStatuses.Ok, new { mount_path = @"V:\mounts\image.vhdx" }, null));
    return Task.FromResult<(string, object?, ProtocolError?)>(
        (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.CapabilityMissing, "未知 action")));
};
await server.StartAsync();

// 经 Pumice 守护进程注册控制面服务与加入者具名代理
using var bridge = new PumiceBridge("http://127.0.0.1:47626");
await bridge.RegisterControlServiceAsync(AppIds.Basalt, server.Port, owner: "rlrs.basalt");
// 加入者侧：var proxy = await bridge.AddServiceProxyAsync(linkId, AppIds.Basalt);

// 客户端（Chert）：通过 Pumice 具名代理连到 /rlrs
await using var client = new RlrsClient(me, ["file.offer"]);
await client.ConnectAsync($"ws://127.0.0.1:{proxyPort}{ProtocolConstants.ControlPath}");
string token = tokens.IssueToken(new AuthToken(AppIds.Chert, deviceId,
    ["basalt.mountImage"], AccessLevel.L1,
    DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), Guid.NewGuid().ToString("N")));
var reply = await client.SendRequestAsync(basalt, "basalt.mountImage",
    new { transfer_id = Guid.NewGuid().ToString("D"), image_type = "vhdx" },
    new AuthInfo(Token: token));
```

Lithic 接入：实现 `IChallengeSigner`（对应 `IIdentitySigner.ExportPublicDigestAsync` / `SignChallengeAsync`）并调用 `DefaultTokenAuthority.ConsumeChallenge`，或用自定义 `ITokenAuthority` 替换默认实现。

## 构建与验证

```bash
cd dotnet
dotnet build
dotnet test                       # 21 PASS
dotnet run --project tools/RlrsE2E # 双 pumice-daemon 真实 QUIC 隧道 E2E（需先构建 Pumice.Daemon）
```

`tools/RlrsE2E` 会启动两个 `pumice-daemon`、交换握手码建链、把 `RlrsServer` 注册为 `rlrs.basalt`、加入者挂具名服务代理并经 WebSocket `/rlrs` 完成 `PING` 与 L1 `basalt.mountImage` 调用，再重建链路验证代理端口保持与调用恢复。默认查找工作区 `Claw/Pumice-P2P/src/Pumice.Daemon/bin/Debug/net10.0/pumice-daemon.dll`，可用 `PUMICE_DAEMON_DLL` 覆盖。
