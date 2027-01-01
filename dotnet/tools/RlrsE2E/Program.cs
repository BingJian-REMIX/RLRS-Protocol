using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Rlrs.Protocol;

const string Device = "11111111-2222-4333-8444-555555555555";
// 优先用环境变量 PUMICE_DAEMON_DLL 指定，默认从工作区根找 Claw/Pumice-P2P 的构建产物
static string FindDaemonDll()
{
    if (Environment.GetEnvironmentVariable("PUMICE_DAEMON_DLL") is { Length: > 0 } env) return env;
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        string candidate = Path.Combine(dir.FullName, "Claw", "Pumice-P2P", "src", "Pumice.Daemon",
            "bin", "Debug", "net10.0", "pumice-daemon.dll");
        if (File.Exists(candidate)) return candidate;
        dir = dir.Parent;
    }
    throw new FileNotFoundException("找不到 pumice-daemon.dll，请设置 PUMICE_DAEMON_DLL");
}

string daemonDll = FindDaemonDll();

static int FreePort(bool udp = false)
{
    if (udp)
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int p = ((IPEndPoint)u.Client.LocalEndPoint!).Port;
        u.Dispose();
        return p;
    }
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

static async Task WaitUntilAsync(Func<Task<bool>> cond, string label, int timeoutMs = 15000)
{
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
    Exception? last = null;
    while (DateTime.UtcNow < deadline)
    {
        try { if (await cond()) return; }
        catch (Exception ex) { last = ex; }
        await Task.Delay(120);
    }
    throw new TimeoutException($"{label} 超时：{last?.Message}");
}

Process SpawnDaemon(int httpPort, int udpPort, int targetPort, string label)
{
    var psi = new ProcessStartInfo("dotnet",
        $"\"{daemonDll}\" daemon --port {httpPort} --udp-port {udpPort} --target-port {targetPort} --no-discovery --label {label} --reconnect-base-ms 300 --reconnect-max-ms 1000")
    { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    var p = Process.Start(psi)!;
    p.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine($"[{label}] {e.Data}"); };
    p.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine($"[{label} ERR] {e.Data}"); };
    p.BeginOutputReadLine();
    p.BeginErrorReadLine();
    return p;
}

var aHttp = FreePort(); var aUdp = FreePort(true);
var bHttp = FreePort(); var bUdp = FreePort(true);
int protocolPort = FreePort();
Console.WriteLine($"PORTS A={aHttp}/{aUdp} B={bHttp}/{bUdp} PROTOCOL={protocolPort}");

using var procA = SpawnDaemon(aHttp, aUdp, protocolPort, "A");
using var procB = SpawnDaemon(bHttp, bUdp, protocolPort, "B");
using var bridgeA = new PumiceBridge($"http://127.0.0.1:{aHttp}");
using var bridgeB = new PumiceBridge($"http://127.0.0.1:{bHttp}");

await WaitUntilAsync(async () => { await bridgeA.GetStatusAsync(); await bridgeB.GetStatusAsync(); return true; }, "守护进程就绪");
Console.WriteLine("STEP 1 daemon 控制面就绪");

var offer = await bridgeA.CreateOfferAsync("e2e-a");
var answer = await bridgeB.CreateAnswerAsync(offer.GetProperty("code").GetString()!, "e2e-b");

var aLinkTask = bridgeA.LinkAsync(code: answer.GetProperty("code").GetString());
var bLink = await bridgeB.LinkAsync(code: offer.GetProperty("code").GetString());
var aLink = await aLinkTask;
Console.WriteLine($"STEP 2 隧道建链 A.link={aLink.GetProperty("link").GetProperty("id").GetString()} B.link={bLink.GetProperty("link").GetProperty("id").GetString()}");

var aStatus = await bridgeA.GetStatusAsync();
var bStatus = await bridgeB.GetStatusAsync();
bool aIsHost = aStatus.GetProperty("links")[0].GetProperty("is_host").GetBoolean();
var host = aIsHost ? bridgeA : bridgeB;
var join = aIsHost ? bridgeB : bridgeA;
var hostLinkId = (aIsHost ? aLink : bLink).GetProperty("link").GetProperty("id").GetString()!;
var joinLinkId = (aIsHost ? bLink : aLink).GetProperty("link").GetProperty("id").GetString()!;
Console.WriteLine($"STEP 3 房主={(aIsHost ? "A" : "B")} 加入者={(aIsHost ? "B" : "A")}");

var tokens = new DefaultTokenAuthority();
var trust = new TrustPolicy(new AutoConsent());
trust.Trust(AppIds.Chert, Device);
var authorizer = new RequestAuthorizer(tokens, trust);
var serverEndpoint = new Endpoint(AppIds.Basalt, Device, Guid.NewGuid().ToString("D"));
var clientEndpoint = new Endpoint(AppIds.Chert, Device, Guid.NewGuid().ToString("D"));

await using var server = new RlrsServer(serverEndpoint, ["basalt.mountImage"], authorizer);
server.RequestReceived += (msg, _) =>
{
    var p = msg.ReadParams<MountParams>();
    return Task.FromResult<(string, object?, ProtocolError?)>(
        (ResponseStatuses.Ok, new { mount_path = @"V:\mounts\" + p?.ImageType, via_pumice = true }, null));
};
await server.StartAsync();
await host.RegisterControlServiceAsync(AppIds.Basalt, server.Port, "e2e-basalt");
Console.WriteLine($"STEP 4 Protocol 服务端 {server.ControlUrl} 已注册为 rlrs.basalt");

var proxy = await join.AddServiceProxyAsync(joinLinkId, AppIds.Basalt);
int proxyPort = proxy.GetProperty("proxy_port").GetInt32();
await using var client = new RlrsClient(clientEndpoint, ["basalt.mountImage"]);
await client.ConnectAsync($"ws://127.0.0.1:{proxyPort}{ProtocolConstants.ControlPath}");
Console.WriteLine($"STEP 5 加入者经 Pumice 具名代理 ws://127.0.0.1:{proxyPort}/rlrs 连上");

var ping = await client.SendRequestAsync(serverEndpoint, ActionNames.Ping, new { seq = 1 }, ttl: 10);
if (ping.Status != ResponseStatuses.Ok) throw new Exception("PING 失败：" + ping.Error?.Message);
string token = tokens.IssueToken(new AuthToken(AppIds.Chert, Device, ["basalt.mountImage"], AccessLevel.L1,
    DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), "nonce-e2e"));
var call1 = await client.SendRequestAsync(serverEndpoint, "basalt.mountImage",
    new { transfer_id = Guid.NewGuid().ToString("D"), image_type = "vhdx" },
    new AuthInfo(Token: token), ttl: 10);
if (call1.Status != ResponseStatuses.Ok) throw new Exception("L1 调用失败：" + call1.Error?.Message);
Console.WriteLine($"STEP 6 跨 QUIC 隧道完成 L1 调用：{call1.Result}");

// 断开旧链路后由用户重新分发握手码重建（跨网段口径），加入者复用原具名代理端口
await host.DeleteLinkAsync(hostLinkId);
await join.DeleteLinkAsync(joinLinkId);
var offer2 = await join.CreateOfferAsync("e2e-rejoin");
var answer2 = await host.CreateAnswerAsync(offer2.GetProperty("code").GetString()!, "e2e-rehost");
var joinLinkTask2 = join.LinkAsync(code: answer2.GetProperty("code").GetString());
var hostLink2 = await host.LinkAsync(code: offer2.GetProperty("code").GetString());
var joinLink2 = await joinLinkTask2;
string newJoinLinkId = joinLink2.GetProperty("link").GetProperty("id").GetString()!;
await host.RegisterControlServiceAsync(AppIds.Basalt, server.Port, "e2e-basalt");
var proxy2 = await join.AddServiceProxyAsync(newJoinLinkId, AppIds.Basalt, proxyPort);
int proxyAfter = proxy2.GetProperty("proxy_port").GetInt32();
if (proxyAfter != proxyPort) throw new Exception($"重建链路后代理端口变化：{proxyPort} -> {proxyAfter}");
Console.WriteLine($"STEP 7 重建链路后具名代理端口保持 {proxyAfter}");

await client.ConnectAsync($"ws://127.0.0.1:{proxyAfter}{ProtocolConstants.ControlPath}");
var call2 = await client.SendRequestAsync(serverEndpoint, "basalt.mountImage",
    new { transfer_id = Guid.NewGuid().ToString("D"), image_type = "iso" },
    new AuthInfo(Token: token), ttl: 10);
if (call2.Status != ResponseStatuses.Ok) throw new Exception("重建链路后 L1 调用失败：" + call2.Error?.Message);
Console.WriteLine($"STEP 8 重建链路后调用恢复：{call2.Result}");
Console.WriteLine("E2E PASS");

sealed class AutoConsent : IUserConsent
{
    public Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct = default)
        => Task.FromResult(true);
}

sealed record MountParams(string? ImageType);
