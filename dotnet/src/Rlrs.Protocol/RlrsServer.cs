using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace Rlrs.Protocol;

public sealed class RlrsServerOptions
{
    /// <summary>监听端口；0 表示自动挑选本机空闲端口。</summary>
    public int Port { get; set; }
    public int MaxFrameBytes { get; set; } = ProtocolConstants.MaxFrameBytes;
    public TimeSpan HeartbeatInterval { get; set; } = ProtocolConstants.HeartbeatInterval;
    public int HeartbeatMaxMisses { get; set; } = ProtocolConstants.HeartbeatMaxMisses;
    public int IdempotencyCacheLimit { get; set; } = 4096;
}

public sealed class ServerSession : IAsyncDisposable
{
    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly int _maxFrameBytes;

    internal ServerSession(WebSocket ws, int maxFrameBytes)
    {
        _ws = ws;
        _maxFrameBytes = maxFrameBytes;
    }

    public string Id { get; } = Guid.NewGuid().ToString("D");
    public Endpoint? RemoteEndpoint { get; internal set; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool IsOpen => _ws.State == WebSocketState.Open;

    public async Task SendAsync(ProtocolMessage message, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(message));
        if (bytes.Length > _maxFrameBytes)
            throw new ProtocolException(ErrorCodes.InvalidParams, "控制面单帧超过 1 MiB");
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); }
        catch { }
        _ws.Dispose();
        _sendGate.Dispose();
    }
}

/// <summary>
/// RLRS-Protocol WebSocket /rlrs 控制面服务端（SPEC §3.1/§6/§7/§9）。
/// 内置 PING/PONG 与 DISCOVER；其余请求经 RequestAuthorizer 鉴权后交给注册的 handler。
/// </summary>
public sealed class RlrsServer : IAsyncDisposable
{
    private readonly Endpoint _local;
    private readonly IReadOnlyList<string> _capabilities;
    private readonly RequestAuthorizer _authorizer;
    private readonly RlrsServerOptions _options;
    private readonly PeerDirectory _directory;
    private readonly ConcurrentDictionary<string, ServerSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProtocolMessage> _responses = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private Task? _watchdog;

    public RlrsServer(
        Endpoint localEndpoint, IEnumerable<string> capabilities,
        RequestAuthorizer? authorizer = null, PeerDirectory? directory = null, RlrsServerOptions? options = null)
    {
        _local = localEndpoint;
        _capabilities = capabilities.ToList();
        _authorizer = authorizer ?? new RequestAuthorizer();
        _directory = directory ?? new PeerDirectory();
        _options = options ?? new RlrsServerOptions();
    }

    public int Port { get; private set; }
    public string ControlUrl => $"ws://127.0.0.1:{Port}{ProtocolConstants.ControlPath}";
    public PeerDirectory Directory => _directory;
    public IReadOnlyCollection<ServerSession> Sessions => _sessions.Values.ToArray();

    public event Func<ProtocolMessage, ServerSession, Task<(string Status, object? Result, ProtocolError? Error)>>? RequestReceived;
    public event Action<ProtocolMessage>? AnnounceReceived;
    public event Func<ProtocolMessage, Task>? EventReceived;

    public Task StartAsync(CancellationToken ct = default)
    {
        int port = _options.Port > 0 ? _options.Port : PickFreeTcpPort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        Port = port;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _watchdog = Task.Run(() => WatchdogAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_listener is { IsListening: true }) _listener.Stop();
        _listener?.Close();
        _listener = null;
        foreach (var s in _sessions.Values) await s.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
        if (_acceptLoop is not null)
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        if (_watchdog is not null)
            try { await _watchdog.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }

    public static int PickFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener is null) return;
        try
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                string path = ctx.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
                if (path != ProtocolConstants.ControlPath)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }
                if (!ctx.Request.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = 426;
                    ctx.Response.StatusDescription = "Upgrade Required";
                    ctx.Response.Close();
                    continue;
                }
                _ = Task.Run(() => ServeWebSocketAsync(ctx, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* HttpListener 关闭时的收尾异常 */ }
    }

    private async Task ServeWebSocketAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        HttpListenerWebSocketContext wsCtx;
        try { wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false); }
        catch { ctx.Response.StatusCode = 400; ctx.Response.Close(); return; }

        var session = new ServerSession(wsCtx.WebSocket, _options.MaxFrameBytes);
        _sessions[session.Id] = session;
        try
        {
            var buffer = new byte[_options.MaxFrameBytes];
            while (session.IsOpen && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                bool closed = false;
                do
                {
                    result = await sessionReceive(wsCtx.WebSocket, buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) { closed = true; break; }
                    if (ms.Length + result.Count > _options.MaxFrameBytes) { closed = true; break; }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                if (closed) break;

                session.LastSeenUtc = DateTimeOffset.UtcNow;
                string json = Encoding.UTF8.GetString(ms.ToArray());
                await HandleMessageAsync(json, session, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 连接关闭 / 监听释放时的收尾异常 */ }
        finally
        {
            _sessions.TryRemove(session.Id, out _);
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static Task<WebSocketReceiveResult> sessionReceive(WebSocket ws, byte[] buffer, CancellationToken ct)
        => ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

    private async Task HandleMessageAsync(string json, ServerSession session, CancellationToken ct)
    {
        var msg = ProtocolMessage.Parse(json, out var parseError);
        if (msg is null || parseError is not null)
        {
            await session.SendAsync(ProtocolMessage.ErrorResponse(Guid.NewGuid().ToString("D"), parseError!), ct).ConfigureAwait(false);
            return;
        }
        switch (msg.EffectiveType)
        {
            case MessageTypes.Announce:
                if (_directory.Update(msg)) AnnounceReceived?.Invoke(msg);
                return;
            case MessageTypes.Event:
                if (EventReceived is not null) await EventReceived(msg).ConfigureAwait(false);
                return;
            case MessageTypes.Response:
                return;
            case MessageTypes.Request:
                await HandleRequestAsync(msg, session, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleRequestAsync(ProtocolMessage msg, ServerSession session, CancellationToken ct)
    {
        session.RemoteEndpoint = msg.From;
        session.LastSeenUtc = DateTimeOffset.UtcNow;

        ProtocolMessage? cached;
        lock (_gate) cached = _responses.GetValueOrDefault(msg.Id);
        if (cached is not null)
        {
            await session.SendAsync(cached, ct).ConfigureAwait(false);
            return;
        }

        ProtocolMessage reply;
        if (msg.Action == ActionNames.Ping)
        {
            reply = ProtocolMessage.Response(msg.Id, ResponseStatuses.Ok, new
            {
                seq = msg.ReadParams<PingParams>()?.Seq,
                ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                status = "ok",
            });
        }
        else if (msg.Action == ActionNames.Discover)
        {
            var filter = msg.ReadParams<DiscoverFilter>();
            reply = ProtocolMessage.Response(msg.Id, ResponseStatuses.Ok, _directory.DiscoverResult(filter));
        }
        else
        {
            var authErr = _authorizer.Authorize(msg, _local, _capabilities, ct);
            if (authErr is not null)
            {
                reply = ProtocolMessage.ErrorResponse(msg.Id, authErr);
            }
            else if (RequestReceived is null)
            {
                reply = ProtocolMessage.ErrorResponse(msg.Id,
                    new ProtocolError(ErrorCodes.CapabilityMissing, "服务端未注册该 action：" + msg.Action));
            }
            else
            {
                try
                {
                    var (status, result, error) = await RequestReceived(msg, session).ConfigureAwait(false);
                    reply = error is not null ? ProtocolMessage.ErrorResponse(msg.Id, error) : ProtocolMessage.Response(msg.Id, status, result);
                }
                catch (ProtocolException ex)
                {
                    reply = ProtocolMessage.ErrorResponse(msg.Id, ex.ToError());
                }
                catch (Exception ex)
                {
                    reply = ProtocolMessage.ErrorResponse(msg.Id, new ProtocolError(ErrorCodes.Busy, ex.Message));
                }
            }
        }

        lock (_gate)
        {
            _responses[msg.Id] = reply;
            if (_responses.Count > _options.IdempotencyCacheLimit)
                foreach (var k in _responses.Keys.Take(_responses.Count - _options.IdempotencyCacheLimit).ToList())
                    _responses.Remove(k);
        }
        await session.SendAsync(reply, ct).ConfigureAwait(false);
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        TimeSpan idleLimit = _options.HeartbeatInterval * _options.HeartbeatMaxMisses;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.HeartbeatInterval, ct).ConfigureAwait(false);
                foreach (var s in _sessions.Values)
                    if (DateTimeOffset.UtcNow - s.LastSeenUtc > idleLimit)
                        await s.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
