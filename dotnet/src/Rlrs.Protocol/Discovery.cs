using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rlrs.Protocol;

public sealed record DiscoverFilter(string? AppId = null, string? Capabilities = null);

/// <summary>
/// 在线「器官」与能力目录（SPEC §5）：以 announce 广播维护，ttl 到期视为 offline。
/// </summary>
public sealed class PeerDirectory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerEntry> _peers = new(StringComparer.Ordinal);
    private readonly TimeSpan _offlineAfter;

    public PeerDirectory(TimeSpan? offlineAfter = null) => _offlineAfter = offlineAfter ?? TimeSpan.FromSeconds(30);

    public sealed record PeerEntry(ProtocolMessage Announce, DateTimeOffset LastSeenUtc)
    {
        public string Key => $"{Announce.DeviceId}|{Announce.InstanceId ?? ""}|{Announce.AppId}";
        public string Status => Announce.Status ?? AnnounceStatuses.Online;
    }

    public bool Update(ProtocolMessage announce)
    {
        if (announce.EffectiveType != MessageTypes.Announce || announce.Validate() is not null) return false;
        var entry = new PeerEntry(announce, DateTimeOffset.UtcNow);
        lock (_gate) _peers[entry.Key] = entry;
        return true;
    }

    public bool Remove(string key) { lock (_gate) return _peers.Remove(key); }

    public int Prune(DateTimeOffset? now = null)
    {
        DateTimeOffset t = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            int before = _peers.Count;
            foreach (var kv in _peers.Where(kv => t - kv.Value.LastSeenUtc > _offlineAfter).ToList())
                _peers.Remove(kv.Key);
            return before - _peers.Count;
        }
    }

    public IReadOnlyList<ProtocolMessage> Query(DiscoverFilter? filter = null)
    {
        Prune();
        lock (_gate)
        {
            return _peers.Values
                .Where(e => e.Status != AnnounceStatuses.Offline)
                .Select(e => e.Announce)
                .Where(a => filter?.AppId is null || string.Equals(a.AppId, filter.AppId, StringComparison.Ordinal))
                .Where(a => filter?.Capabilities is null
                    || (a.Capabilities?.Contains(filter.Capabilities, StringComparer.Ordinal) ?? false))
                .OrderBy(a => a.AppId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public object DiscoverResult(DiscoverFilter? filter = null) => new { peers = Query(filter) };
}

/// <summary>
/// 发现面信标：UDP 47624 广播/监听 + `_rlrs._udp.local` mDNS TXT 记录构造（SPEC §3.4/§5）。
/// Pumice 的 `_pumice-p2p._udp.local` 只做链路层发现，两者职责分离。
/// </summary>
public sealed class DiscoveryBeacon : IDisposable
{
    private readonly Endpoint _endpoint;
    private readonly string _ip;
    private readonly int _port;
    private readonly IReadOnlyList<string> _capabilities;
    private readonly IReadOnlyList<string>? _pendingCapabilities;
    private readonly string _appVersion;
    private readonly bool _trustRequired;
    private readonly LinkCapability? _link;
    private readonly PeerDirectory _directory;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private string _status = AnnounceStatuses.Online;
    private Task? _loop;

    public DiscoveryBeacon(
        Endpoint endpoint, string ip, int port, IEnumerable<string> capabilities,
        PeerDirectory? directory = null, string appVersion = "0.0.0",
        bool trustRequired = true, LinkCapability? link = null,
        IReadOnlyList<string>? pendingCapabilities = null,
        int listenPort = ProtocolConstants.DiscoveryUdpPort,
        string broadcastAddress = "255.255.255.255")
    {
        _endpoint = endpoint;
        _ip = ip;
        _port = port;
        _capabilities = capabilities.ToList();
        _pendingCapabilities = pendingCapabilities;
        _appVersion = appVersion;
        _trustRequired = trustRequired;
        _link = link;
        _directory = directory ?? new PeerDirectory();
        _udp = new UdpClient();
        _udp.EnableBroadcast = true;
        _udp.ExclusiveAddressUse = false;
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
        BroadcastEndPoint = new IPEndPoint(IPAddress.Parse(broadcastAddress), listenPort);
    }

    public PeerDirectory Directory => _directory;
    public IPEndPoint BroadcastEndPoint { get; }
    public ProtocolMessage CurrentAnnounce => BuildAnnounce();

    public string Status
    {
        get { lock (_gate) return _status; }
        set { lock (_gate) _status = value; }
    }

    public event Action<ProtocolMessage>? AnnounceReceived;

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void AnnounceOnce() => Broadcast(BuildAnnounce());

    public void Broadcast(ProtocolMessage message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(message));
        _udp.Send(bytes, bytes.Length, BroadcastEndPoint);
    }

    /// <summary>构造 `_rlrs._udp.local` mDNS TXT 键值（键小写，值 UTF-8 长度前缀）。</summary>
    public byte[] BuildMdnsTxtRecords()
    {
        var fields = new Dictionary<string, string>
        {
            ["v"] = ProtocolConstants.Version,
            ["app"] = _endpoint.AppId,
            ["device"] = _endpoint.DeviceId ?? "",
            ["instance"] = _endpoint.InstanceId ?? "",
            ["ip"] = _ip,
            ["port"] = _port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["status"] = Status,
            ["caps"] = string.Join(",", _capabilities),
            ["trust"] = _trustRequired ? "1" : "0",
            ["svc"] = ProtocolConstants.MdnsService,
        };
        using var ms = new MemoryStream();
        foreach (var kv in fields)
        {
            byte[] key = Encoding.UTF8.GetBytes(kv.Key);
            byte[] val = Encoding.UTF8.GetBytes(kv.Value);
            ms.WriteByte((byte)(key.Length + 1 + val.Length));
            ms.Write(key);
            ms.WriteByte((byte)'=');
            ms.Write(val);
        }
        return ms.ToArray();
    }

    public ProtocolMessage BuildAnnounce()
        => ProtocolMessage.Announce(_endpoint, _ip, _port, _capabilities, _appVersion, Status,
            _trustRequired, _link, _pendingCapabilities);

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(ProtocolConstants.AnnounceInterval);
        var receive = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try { result = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception) { break; } // 包含 Dispose 后的 ObjectDisposedException / SocketException

                try
                {
                    var msg = ProtocolMessage.Parse(Encoding.UTF8.GetString(result.Buffer), out _);
                    // 广播会被本机所有同端口 socket 收到，忽略本实例自己的 announce
                    bool self = msg is not null && msg.AppId == _endpoint.AppId
                        && msg.InstanceId == _endpoint.InstanceId;
                    if (msg is not null && !self && _directory.Update(msg)) AnnounceReceived?.Invoke(msg);
                }
                catch (DecoderFallbackException) { /* 忽略非 UTF-8 干扰包 */ }
            }
        });

        try
        {
            AnnounceOnce();
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                _directory.Prune();
                AnnounceOnce();
            }
        }
        catch (OperationCanceledException) { }
        finally { await receive.ConfigureAwait(false); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
