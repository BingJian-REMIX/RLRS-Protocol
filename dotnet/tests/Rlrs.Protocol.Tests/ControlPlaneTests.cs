using System.Net.Http;
using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class ControlPlaneTests
{
    private static readonly string Device = "11111111-2222-4333-8444-555555555555";

    private sealed class Consent : IUserConsent
    {
        public bool Grant = true;
        public int Calls;
        public Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Grant);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public DefaultTokenAuthority Tokens { get; } = new();
        public TrustPolicy Trust { get; }
        public Consent Consent { get; } = new();
        public PeerDirectory Directory { get; } = new();
        public RlrsServer Server { get; }
        public RlrsClient Client { get; }
        public Endpoint ServerEndpoint { get; } = new(AppIds.Chert, Device, Guid.NewGuid().ToString("D"));
        public Endpoint ClientEndpoint { get; } = new(AppIds.Agate, Device, Guid.NewGuid().ToString("D"));

        public Fixture()
        {
            Trust = new TrustPolicy(Consent);
            Trust.Trust(AppIds.Agate, Device);
            var authorizer = new RequestAuthorizer(Tokens, Trust);
            Server = new RlrsServer(ServerEndpoint, ["chert.installModpack"], authorizer, Directory);
            Server.RequestReceived += (msg, _) =>
            {
                if (msg.Action == "chert.installModpack")
                {
                    var p = msg.ReadParams<InstallParams>();
                    return Task.FromResult<(string, object?, ProtocolError?)>(
                        (ResponseStatuses.Ok, new { installed = true, name = p?.Name }, null));
                }
                return Task.FromResult<(string, object?, ProtocolError?)>(
                    (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.CapabilityMissing, "未知 action")));
            };
            Server.StartAsync().GetAwaiter().GetResult();
            Client = new RlrsClient(ClientEndpoint, ["file.offer"]);
            Client.ConnectAsync(Server.ControlUrl).GetAwaiter().GetResult();
        }

        public string Token(AccessLevel level, params string[] caps)
            => Tokens.IssueToken(new AuthToken(AppIds.Agate, Device, caps, level,
                DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), Guid.NewGuid().ToString("N")));

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private sealed record InstallParams(string? Name);

    [Fact]
    public async Task 真实WebSocket回环完成PING_DISCOVER与L1业务调用()
    {
        await using var f = new Fixture();
        var ping = await f.Client.SendRequestAsync(f.ServerEndpoint, ActionNames.Ping, new { seq = 7 });
        Assert.Equal(ResponseStatuses.Ok, ping.Status);
        Assert.Equal(7, ping.ReadResult<PingParams>()?.Seq);

        f.Directory.Update(ProtocolMessage.Announce(f.ServerEndpoint, "127.0.0.1", f.Server.Port,
            ["chert.installModpack"], "2.6.0"));
        var discover = await f.Client.SendRequestAsync(f.ServerEndpoint, ActionNames.Discover,
            new { app_id = AppIds.Chert });
        Assert.Equal(ResponseStatuses.Ok, discover.Status);
        using var doc = System.Text.Json.JsonDocument.Parse(discover.Result!.Value.GetRawText());
        Assert.Equal(1, doc.RootElement.GetProperty("peers").GetArrayLength());

        var token = f.Token(AccessLevel.L1, "chert.installModpack");
        var resp = await f.Client.SendRequestAsync(f.ServerEndpoint, "chert.installModpack",
            new { transfer_id = Guid.NewGuid().ToString("D"), name = "modpack.zip" },
            new AuthInfo(Token: token));
        Assert.Equal(ResponseStatuses.Ok, resp.Status);
        Assert.True(resp.ReadResult<InstallResult>()!.Installed);
        Assert.Equal("modpack.zip", resp.ReadResult<InstallResult>()!.Name);
    }

    private sealed record InstallResult(bool Installed, string? Name);

    [Fact]
    public async Task 未授权与用户拒绝返回正确错误码()
    {
        await using var f = new Fixture();
        var missing = await f.Client.SendRequestAsync(f.ServerEndpoint, "chert.installModpack",
            new { name = "a.zip" });
        Assert.Equal(ResponseStatuses.Error, missing.Status);
        Assert.Equal(ErrorCodes.AuthRequired, missing.Error!.Code);

        f.Consent.Grant = false;
        var denied = await f.Client.SendRequestAsync(f.ServerEndpoint, "chert.installModpack",
            new { name = "a.zip" }, new AuthInfo(Token: f.Token(AccessLevel.L1, "chert.installModpack")));
        Assert.Equal(ErrorCodes.Forbidden, denied.Error!.Code);
    }

    [Fact]
    public async Task 相同id重发幂等返回首次响应()
    {
        await using var f = new Fixture();
        string id = Guid.NewGuid().ToString("D");
        var token = f.Token(AccessLevel.L1, "chert.installModpack");
        var first = await f.Client.SendRequestAsync(f.ServerEndpoint, "chert.installModpack",
            new { name = "first.zip" }, new AuthInfo(Token: token), id: id);
        var second = await f.Client.SendRequestAsync(f.ServerEndpoint, "chert.installModpack",
            new { name = "second.zip" }, new AuthInfo(Token: token), id: id);
        Assert.Equal(ResponseStatuses.Ok, second.Status);
        Assert.Equal("first.zip", second.ReadResult<InstallResult>()!.Name);
        Assert.Equal(first.Result!.Value.GetRawText(), second.Result!.Value.GetRawText());
        Assert.Equal(1, f.Consent.Calls);
    }

    [Fact]
    public async Task 事件与发现广播经控制面分发()
    {
        await using var f = new Fixture();
        var ev = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ann = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.EventReceived += m => { if (m.Action == "status.changed") ev.TrySetResult(m); return Task.CompletedTask; };
        f.Server.AnnounceReceived += m => ann.TrySetResult(m);

        await f.Client.SendEventAsync("status.changed", new { status = "busy" });
        await f.Client.SendAnnounceAsync("127.0.0.1", 8900, ["file.offer"]); // 客户端向服务端广播

        var receivedEvent = await ev.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("status.changed", receivedEvent.Action);
        var receivedAnnounce = await ann.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(MessageTypes.Announce, receivedAnnounce.EffectiveType);
        Assert.Equal(AppIds.Agate, receivedAnnounce.AppId);
    }

    [Fact]
    public async Task 非rlrs路径与非WebSocket升级被拒绝()
    {
        await using var f = new Fixture();
        using var http = new HttpClient();
        var r404 = await http.GetAsync($"http://127.0.0.1:{f.Server.Port}/other");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, r404.StatusCode);
        var r426 = await http.GetAsync($"http://127.0.0.1:{f.Server.Port}{ProtocolConstants.ControlPath}");
        Assert.Equal(System.Net.HttpStatusCode.UpgradeRequired, r426.StatusCode);
    }
}
