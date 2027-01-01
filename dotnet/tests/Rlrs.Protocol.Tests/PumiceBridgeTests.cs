using System.Net;
using System.Text;
using System.Text.Json;
using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class PumiceBridgeTests
{
    private sealed class FakeDaemon : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        public List<(string Path, JsonElement Body)> Calls { get; } = [];
        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}/";
        public bool FailNext { get; set; }

        public FakeDaemon()
        {
            Port = RlrsServer.PickFreeTcpPort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                string body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                JsonElement parsed = default;
                if (!string.IsNullOrWhiteSpace(body))
                    using (var doc = JsonDocument.Parse(body)) parsed = doc.RootElement.Clone();
                lock (Calls) Calls.Add((ctx.Request.Url!.AbsolutePath, parsed));

                string reply;
                int status = 200;
                if (FailNext)
                {
                    FailNext = false;
                    status = 400;
                    reply = "{\"ok\":false,\"error\":{\"code\":\"E_ROUTE_NOT_FOUND\",\"message\":\"服务未登记\"}}";
                }
                else
                {
                    reply = ctx.Request.Url.AbsolutePath switch
                    {
                        "/v1/status" => "{\"ok\":true,\"version\":\"0.2.1\"}",
                        "/v1/services" => "{\"ok\":true,\"service\":{\"name\":\"rlrs.chert\"}}",
                        "/v1/offer" => "{\"ok\":true,\"code\":\"CHERT2:abc\"}",
                        _ => "{\"ok\":true}",
                    };
                }
                byte[] bytes = Encoding.UTF8.GetBytes(reply);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() { _cts.Cancel(); _listener.Stop(); _listener.Close(); }
    }

    [Fact]
    public async Task 服务注册与握手码桥接符合Pumice守护进程契约()
    {
        using var daemon = new FakeDaemon();
        using var bridge = new PumiceBridge(daemon.Url);
        string owner = "rlrs.chert";

        await bridge.RegisterControlServiceAsync(AppIds.Chert, 8925, owner);
        await bridge.RegisterHubServiceAsync(8925, "rlrs.brain");
        Guid tid = Guid.NewGuid();
        await bridge.RegisterTransferServiceAsync(tid, 39210, TimeSpan.FromMinutes(3), owner);
        await bridge.UnregisterServiceAsync("xfer." + tid.ToString("D"), owner);
        var offer = await bridge.CreateOfferAsync("test");
        var status = await bridge.GetStatusAsync();

        Assert.Equal("CHERT2:abc", offer.GetProperty("code").GetString());
        Assert.Equal("0.2.1", status.GetProperty("version").GetString());

        List<(string Path, JsonElement Body)> calls;
        lock (daemon.Calls) calls = daemon.Calls.ToList();
        Assert.Equal(AppIds.Chert, calls[0].Body.GetProperty("name").GetString());
        Assert.Equal(8925, calls[0].Body.GetProperty("port").GetInt32());
        Assert.Equal("rlrs", calls[1].Body.GetProperty("name").GetString());
        Assert.Equal("xfer." + tid.ToString("D").ToLowerInvariant(), calls[2].Body.GetProperty("name").GetString());
        Assert.Equal(180, calls[2].Body.GetProperty("ttl_seconds").GetInt32());

        await Assert.ThrowsAsync<ArgumentException>(() => bridge.RegisterControlServiceAsync("rlrs.cobalt", 1234));
        daemon.FailNext = true;
        var ex = await Assert.ThrowsAsync<ProtocolException>(() => bridge.GetLinksAsync());
        Assert.Equal(ErrorCodes.RouteNotFound, ex.Code);
    }
}
