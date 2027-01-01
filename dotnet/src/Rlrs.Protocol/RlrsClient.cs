using System.Net.WebSockets;
using System.Text;

namespace Rlrs.Protocol;

public sealed class RlrsClientOptions
{
    public TimeSpan HeartbeatInterval { get; set; } = ProtocolConstants.HeartbeatInterval;
    public int HeartbeatMaxMisses { get; set; } = ProtocolConstants.HeartbeatMaxMisses;
    public TimeSpan ConnectTimeout { get; set; } = ProtocolConstants.HandshakeTimeout;
    public int MaxFrameBytes { get; set; } = ProtocolConstants.MaxFrameBytes;
    /// <summary>收到请求但未注册 handler 时是否自动回 E_NOT_FOUND。</summary>
    public bool AutoRejectUnhandledRequests { get; set; } = true;
}

/// <summary>
/// RLRS-Protocol WebSocket /rlrs 控制面客户端（SPEC §3.1/§3.5/§7）。
/// 负责信封收发、心跳、请求超时、幂等重试与事件分发；不搬运业务字节流。
/// </summary>
public sealed class RlrsClient : IAsyncDisposable
{
    private readonly Endpoint _local;
    private readonly IReadOnlyList<string> _capabilities;
    private readonly RlrsClientOptions _options;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<ProtocolMessage>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProtocolMessage> _idempotency = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _lifetime;
    private Task? _receiveLoop;
    private Task? _heartbeatLoop;
    private int _missedHeartbeats;
    private int _seq;

    public RlrsClient(Endpoint localEndpoint, IEnumerable<string>? capabilities = null, RlrsClientOptions? options = null)
    {
        _local = localEndpoint;
        _capabilities = (capabilities ?? Array.Empty<string>()).ToList();
        _options = options ?? new RlrsClientOptions();
    }

    public Endpoint LocalEndpoint => _local;
    public IReadOnlyList<string> Capabilities => _capabilities;
    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public event Func<ProtocolMessage, Task<(string Status, object? Result, ProtocolError? Error)>>? RequestReceived;
    public event Func<ProtocolMessage, Task>? EventReceived;
    public event Action<ProtocolMessage>? AnnounceReceived;
    public event Action<string>? Disconnected;

    public async Task ConnectAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.AbsolutePath.TrimEnd('/') != ProtocolConstants.ControlPath)
            throw new ArgumentException($"控制面端点路径必须为 {ProtocolConstants.ControlPath}", nameof(url));

        await DisconnectAsync().ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ConnectTimeout);

        var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            ws.Dispose();
            throw;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) { _socket = ws; _lifetime = cts; }
        _missedHeartbeats = 0;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(ws, cts.Token));
        _heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(cts.Token));
    }

    /// <summary>发送带 id 的请求并等待响应；用相同 id 重发返回首次响应（幂等）。</summary>
    public async Task<ProtocolMessage> SendRequestAsync(
        Endpoint to, string action, object? parameters = null,
        AuthInfo? auth = null, int? ttl = null, string? id = null, CancellationToken ct = default)
    {
        if (!IsConnected || _socket is null)
            throw new ProtocolException(ErrorCodes.NotFound, "控制面尚未连接");
        id ??= Guid.NewGuid().ToString("D");
        int effectiveTtl = ttl ?? ProtocolConstants.DefaultRequestTtlSeconds;

        lock (_gate)
            if (_idempotency.TryGetValue(id, out var cached)) return cached;

        var request = ProtocolMessage.Request(_local, to, action, parameters, auth, effectiveTtl, id);
        var tcs = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[id] = tcs;

        try
        {
            await SendFrameAsync(ProtocolJson.Serialize(request), ct).ConfigureAwait(false);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromSeconds(effectiveTtl));
            using (timer.Token.Register(() => tcs.TrySetException(new ProtocolException(ErrorCodes.Timeout, $"请求 {id} 超时（{effectiveTtl}s）"))))
            {
                var response = await tcs.Task.ConfigureAwait(false);
                lock (_gate) _idempotency[id] = response;
                return response;
            }
        }
        finally
        {
            lock (_gate) _pending.Remove(id);
        }
    }

    /// <summary>与 SendRequestAsync 相同，但 status=error 时直接抛 ProtocolException。</summary>
    public async Task<T?> CallAsync<T>(
        Endpoint to, string action, object? parameters = null,
        AuthInfo? auth = null, int? ttl = null, CancellationToken ct = default) where T : class
    {
        var response = await SendRequestAsync(to, action, parameters, auth, ttl, ct: ct).ConfigureAwait(false);
        if (response.Status == ResponseStatuses.Error)
            throw new ProtocolException(response.Error?.Code ?? ErrorCodes.InvalidParams,
                response.Error?.Message ?? "协议错误");
        return response.ReadResult<T>();
    }

    public Task SendEventAsync(string action, object? parameters = null, CancellationToken ct = default)
        => SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.Event(_local, action, parameters)), ct);

    public Task SendAnnounceAsync(
        string ip, int port, IReadOnlyList<string> capabilities, string appVersion = "0.0.0",
        string status = AnnounceStatuses.Online, bool trustRequired = true, LinkCapability? link = null,
        CancellationToken ct = default)
        => SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.Announce(
            _local, ip, port, capabilities, appVersion, status, trustRequired, link)), ct);

    public async Task DisconnectAsync()
    {
        CancellationTokenSource? lifetime;
        ClientWebSocket? ws;
        lock (_gate)
        {
            lifetime = _lifetime;
            _lifetime = null;
            ws = _socket;
            _socket = null;
        }
        if (lifetime is not null)
        {
            try { lifetime.Cancel(); lifetime.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        if (ws is not null)
        {
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); }
            catch { /* 断链时不必等对端回握手 */ }
            ws.Dispose();
        }
        lock (_gate)
        {
            foreach (var tcs in _pending.Values) tcs.TrySetException(new ProtocolException(ErrorCodes.NotFound, "连接已关闭"));
            _pending.Clear();
        }
    }

    private async Task SendFrameAsync(string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > _options.MaxFrameBytes)
            throw new ProtocolException(ErrorCodes.InvalidParams, "控制面单帧超过 1 MiB");
        var ws = _socket ?? throw new ProtocolException(ErrorCodes.NotFound, "控制面尚未连接");
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        string? reason = null;
        try
        {
            var buffer = new byte[_options.MaxFrameBytes];
            bool closed = false;
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && !closed)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        reason = result.CloseStatusDescription ?? "对端关闭";
                        closed = true;
                        break;
                    }
                    if (ms.Length + result.Count > _options.MaxFrameBytes)
                    {
                        reason = "帧超过 1 MiB";
                        closed = true;
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (closed) break;
                string json = Encoding.UTF8.GetString(ms.ToArray());
                await HandleIncomingAsync(json, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { reason = ex.Message; }
        finally
        {
            // 只清理本接收循环所属的连接：若调用方已发起新 ConnectAsync，
            // 旧循环的迟到收尾不得把新 _socket / _lifetime 一起关掉。
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            ws.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_socket, ws))
                {
                    _socket = null;
                    foreach (var tcs in _pending.Values)
                        tcs.TrySetException(new ProtocolException(ErrorCodes.NotFound, "连接已关闭"));
                    _pending.Clear();
                }
            }
            Disconnected?.Invoke(reason ?? "连接断开");
        }
    }

    private async Task HandleIncomingAsync(string json, CancellationToken ct)
    {
        var msg = ProtocolMessage.Parse(json, out var parseError);
        if (msg is null || parseError is not null)
        {
            await SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.ErrorResponse(Guid.NewGuid().ToString("D"), parseError!)), ct)
                .ConfigureAwait(false);
            return;
        }
        switch (msg.EffectiveType)
        {
            case MessageTypes.Response:
                lock (_gate)
                    if (_pending.TryGetValue(msg.Id, out var tcs)) { _pending.Remove(msg.Id); tcs.TrySetResult(msg); }
                return;
            case MessageTypes.Event:
                if (EventReceived is not null) await EventReceived(msg).ConfigureAwait(false);
                return;
            case MessageTypes.Announce:
                AnnounceReceived?.Invoke(msg);
                return;
            case MessageTypes.Request:
                await HandleRequestAsync(msg, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleRequestAsync(ProtocolMessage msg, CancellationToken ct)
    {
        if (msg.Action == ActionNames.Ping)
        {
            await SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.Response(msg.Id, ResponseStatuses.Ok,
                new { seq = msg.ReadParams<PingParams>()?.Seq, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), status = "ok" })), ct)
                .ConfigureAwait(false);
            return;
        }
        if (RequestReceived is null)
        {
            if (_options.AutoRejectUnhandledRequests)
                await SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.ErrorResponse(msg.Id,
                    new ProtocolError(ErrorCodes.CapabilityMissing, "客户端未注册该 action"))), ct).ConfigureAwait(false);
            return;
        }
        var (status, result, err) = await RequestReceived(msg).ConfigureAwait(false);
        var reply = err is not null
            ? ProtocolMessage.ErrorResponse(msg.Id, err)
            : ProtocolMessage.Response(msg.Id, status, result);
        await SendFrameAsync(ProtocolJson.Serialize(reply), ct).ConfigureAwait(false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.HeartbeatInterval, ct).ConfigureAwait(false);
                var tcs = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                string id = Guid.NewGuid().ToString("D");
                lock (_gate) _pending[id] = tcs;
                try
                {
                    await SendFrameAsync(ProtocolJson.Serialize(ProtocolMessage.Request(
                        _local, _local, ActionNames.Ping, new { seq = Interlocked.Increment(ref _seq) }, id: id)), ct)
                        .ConfigureAwait(false);
                    using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timer.CancelAfter(TimeSpan.FromSeconds(5));
                    using (timer.Token.Register(() => tcs.TrySetCanceled()))
                    {
                        await tcs.Task.ConfigureAwait(false);
                        _missedHeartbeats = 0;
                    }
                }
                catch
                {
                    if (Interlocked.Increment(ref _missedHeartbeats) >= _options.HeartbeatMaxMisses)
                    {
                        await DisconnectAsync().ConfigureAwait(false);
                        Disconnected?.Invoke("心跳超时（连续 3 次无 PONG）");
                        return;
                    }
                }
                finally { lock (_gate) _pending.Remove(id); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        if (_receiveLoop is not null)
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        if (_heartbeatLoop is not null)
            try { await _heartbeatLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }
}

public sealed record PingParams(int? Seq);
