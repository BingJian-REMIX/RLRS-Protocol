using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class DiscoveryTests
{
    private static int FreeUdpPort()
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)u.Client.LocalEndPoint!).Port;
        u.Dispose();
        return port;
    }

    [Fact]
    public async Task UDP47624口径广播与能力目录过滤()
    {
        Assert.Equal(47624, ProtocolConstants.DiscoveryUdpPort);
        Assert.Equal("_rlrs._udp.local", ProtocolConstants.MdnsService);

        int port = FreeUdpPort();
        var device = "11111111-2222-4333-8444-555555555555";
        var basalt = new Endpoint(AppIds.Basalt, device, Guid.NewGuid().ToString("D"));
        var dirA = new PeerDirectory();
        var dirB = new PeerDirectory();
        var got = new ConcurrentQueue<ProtocolMessage>();

        using var a = new DiscoveryBeacon(basalt, "127.0.0.1", 8925, ["basalt.mountImage", "basalt.extractJava8"],
            dirA, "1.9.0", link: new LinkCapability(true, true), listenPort: port);
        using var b = new DiscoveryBeacon(new Endpoint(AppIds.Chert, device), "127.0.0.1", 25565,
            [], dirB, "2.6.0", listenPort: port);
        b.AnnounceReceived += m => got.Enqueue(m);

        a.Start();
        b.Start();
        a.AnnounceOnce();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (got.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.False(got.IsEmpty, "未收到 UDP 发现广播");
        Assert.True(got.TryDequeue(out var msg));
        Assert.Equal(AppIds.Basalt, msg!.AppId);
        Assert.Equal(8925, msg.Port);
        Assert.Contains("basalt.mountImage", msg.Capabilities!);
        Assert.True(dirB.Query(new DiscoverFilter(AppIds.Basalt, "basalt.mountImage")).Count >= 1);
        Assert.Empty(dirB.Query(new DiscoverFilter(AppIds.Chert)));
    }

    [Fact]
    public void mDNS_TXT记录格式与TTL过期()
    {
        var device = "11111111-2222-4333-8444-555555555555";
        using var beacon = new DiscoveryBeacon(new Endpoint(AppIds.Agate, device), "192.168.1.9", 47627,
            ["file.offer"], listenPort: FreeUdpPort());
        byte[] txt = beacon.BuildMdnsTxtRecords();
        var fields = new Dictionary<string, string>();
        int i = 0;
        while (i < txt.Length)
        {
            int len = txt[i++];
            string item = System.Text.Encoding.UTF8.GetString(txt, i, len);
            i += len;
            int eq = item.IndexOf('=');
            Assert.True(eq > 0, $"len={len} item={item} hex={Convert.ToHexString(txt)}");
            fields[item[..eq]] = item[(eq + 1)..];
        }
        Assert.Equal("1.0", fields["v"]);
        Assert.Equal("rlrs.agate", fields["app"]);
        Assert.Equal("_rlrs._udp.local", fields["svc"]);
        Assert.Equal("file.offer", fields["caps"]);

        var dir = new PeerDirectory(TimeSpan.FromMilliseconds(80));
        Assert.True(dir.Update(beacon.CurrentAnnounce));
        Assert.Single(dir.Query());
        Thread.Sleep(150);
        Assert.Empty(dir.Query());
    }
}
