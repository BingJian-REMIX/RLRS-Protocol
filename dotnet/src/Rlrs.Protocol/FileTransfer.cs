using System.Security.Cryptography;
using System.Text.Json;

namespace Rlrs.Protocol;

public sealed record FileOfferParams(
    Guid TransferId,
    string Name,
    long Size,
    string Sha256,
    string? Mime = null,
    int? ChunkSize = null,
    string? Direction = null,
    long? ExpiresAt = null);

public sealed record FileAcceptParams(
    Guid TransferId,
    bool Accept,
    long? Offset = 0,
    string? Reason = null);

public sealed record FileCommitParams(
    Guid TransferId,
    string Sha256,
    long? Bytes = null);

public sealed record FileAbortParams(
    Guid TransferId,
    string? Reason = null);

public enum TransferState { Offered, Accepted, Streaming, Committed, Aborted }

public sealed class FileTransferSession
{
    private readonly object _gate = new();

    public FileOfferParams Offer { get; }
    public TransferState State { get; private set; } = TransferState.Offered;
    public long Offset { get; private set; }
    public string? AbortReason { get; private set; }
    public string? ReceivedSha256 { get; private set; }

    public FileTransferSession(FileOfferParams offer)
    {
        Offer = offer;
        if (offer.Size < 0) throw new ArgumentOutOfRangeException(nameof(offer));
        if (offer.ChunkSize is < 1) throw new ArgumentOutOfRangeException(nameof(offer));
        if (!IsSha256(offer.Sha256)) throw new ArgumentException("sha256 必须是 64 位十六进制", nameof(offer));
        if (offer.Direction is not (null or "push" or "pull")) throw new ArgumentException("direction 只能是 push/pull", nameof(offer));
    }

    public ProtocolError? Accept(FileAcceptParams p)
    {
        lock (_gate)
        {
            if (State != TransferState.Offered)
                return new ProtocolError(ErrorCodes.InvalidParams, $"当前状态 {State} 不可 accept");
            if (p.TransferId != Offer.TransferId)
                return new ProtocolError(ErrorCodes.InvalidParams, "transfer_id 不匹配");
            if (p.Offset is < 0 || p.Offset > Offer.Size)
                return new ProtocolError(ErrorCodes.InvalidParams, "offset 超出文件范围");
            if (!p.Accept)
            {
                State = TransferState.Aborted;
                AbortReason = p.Reason ?? "receiver rejected";
                return new ProtocolError(ErrorCodes.TransferRejected, AbortReason);
            }
            Offset = p.Offset ?? 0;
            State = p.Offset == Offer.Size ? TransferState.Streaming : TransferState.Accepted;
            return null;
        }
    }

    public void MarkStreaming() { lock (_gate) if (State == TransferState.Accepted) State = TransferState.Streaming; }

    /// <summary>commit 时核对 SHA-256 与字节数；不一致返回 E_HASH_MISMATCH，调用方应删除临时文件。</summary>
    public ProtocolError? Commit(FileCommitParams p)
    {
        lock (_gate)
        {
            if (State is TransferState.Committed or TransferState.Aborted)
                return new ProtocolError(ErrorCodes.InvalidParams, $"当前状态 {State} 不可 commit");
            if (p.TransferId != Offer.TransferId)
                return new ProtocolError(ErrorCodes.InvalidParams, "transfer_id 不匹配");
            if (!IsSha256(p.Sha256))
                return new ProtocolError(ErrorCodes.InvalidParams, "commit sha256 非法");
            ReceivedSha256 = p.Sha256;
            if (p.Bytes is { } bytes && bytes != Offer.Size)
                return new ProtocolError(ErrorCodes.HashMismatch, $"字节数不匹配：期望 {Offer.Size}，实收 {bytes}");
            if (!string.Equals(p.Sha256, Offer.Sha256, StringComparison.OrdinalIgnoreCase))
                return new ProtocolError(ErrorCodes.HashMismatch, "SHA-256 与 file.offer 不一致，临时文件必须删除");
            State = TransferState.Committed;
            return null;
        }
    }

    public ProtocolError? Abort(FileAbortParams p)
    {
        lock (_gate)
        {
            if (State is TransferState.Committed or TransferState.Aborted)
                return new ProtocolError(ErrorCodes.InvalidParams, $"当前状态 {State} 不可 abort");
            State = TransferState.Aborted;
            AbortReason = p.Reason;
            return null;
        }
    }

    public static bool IsSha256(string? s)
        => s is not null && s.Length == 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));
}

/// <summary>
/// 文件流转控制状态机（SPEC §8）。只处理元数据与哈希；
/// 实际字节流由调用方经 Pumice 数据面 `xfer.&lt;transfer_id&gt;` 传输，本类绝不搬运文件内容。
/// </summary>
public sealed class FileTransferManager
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, FileTransferSession> _sessions = new();

    public IReadOnlyCollection<FileTransferSession> Sessions
    {
        get { lock (_gate) return _sessions.Values.ToArray(); }
    }

    public FileTransferSession? Get(Guid id) { lock (_gate) return _sessions.GetValueOrDefault(id); }

    /// <summary>处理一条 file.* 请求，返回响应 status / result / error。</summary>
    public (string Status, object? Result, ProtocolError? Error) Handle(ProtocolMessage message)
    {
        if (message.Action is null || !message.Action.StartsWith("file.", StringComparison.Ordinal))
            return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "不是 file.* 动作"));
        if (message.Params is not { ValueKind: System.Text.Json.JsonValueKind.Object } raw)
            return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "file.* 缺少 params 对象"));

        try
        {
            switch (message.Action)
            {
                case ActionNames.FileOffer:
                {
                    var p = raw.Deserialize<FileOfferParams>(ProtocolJson.Options);
                    if (p is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "file.offer 参数缺失"));
                    lock (_gate)
                    {
                        if (_sessions.ContainsKey(p.TransferId))
                            return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "transfer_id 已存在"));
                        _sessions[p.TransferId] = new FileTransferSession(p);
                    }
                    return (ResponseStatuses.Accepted, new { transfer_id = p.TransferId, service = $"xfer.{p.TransferId:D}" }, null);
                }
                case ActionNames.FileAccept:
                {
                    var p = raw.Deserialize<FileAcceptParams>(ProtocolJson.Options);
                    if (p is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "file.accept 参数缺失"));
                    var s = Get(p.TransferId);
                    if (s is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.NotFound, "transfer_id 不存在"));
                    var err = s.Accept(p);
                    return err is not null
                        ? (err.Code == ErrorCodes.TransferRejected ? ResponseStatuses.Rejected : ResponseStatuses.Error, null, err)
                        : (ResponseStatuses.Ok, new { transfer_id = p.TransferId, offset = s.Offset }, null);
                }
                case ActionNames.FileCommit:
                {
                    var p = raw.Deserialize<FileCommitParams>(ProtocolJson.Options);
                    if (p is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "file.commit 参数缺失"));
                    var s = Get(p.TransferId);
                    if (s is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.NotFound, "transfer_id 不存在"));
                    var err = s.Commit(p);
                    return err is not null ? (ResponseStatuses.Error, null, err)
                        : (ResponseStatuses.Ok, new { transfer_id = p.TransferId, sha256 = s.ReceivedSha256 }, null);
                }
                case ActionNames.FileAbort:
                {
                    var p = raw.Deserialize<FileAbortParams>(ProtocolJson.Options);
                    if (p is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, "file.abort 参数缺失"));
                    var s = Get(p.TransferId);
                    if (s is null) return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.NotFound, "transfer_id 不存在"));
                    var err = s.Abort(p);
                    return err is not null ? (ResponseStatuses.Error, null, err)
                        : (ResponseStatuses.Ok, new { transfer_id = p.TransferId, aborted = true }, null);
                }
                default:
                    return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.CapabilityMissing, "未知 file.* 动作：" + message.Action));
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.InvalidParams, ex.Message));
        }
    }

    /// <summary>回收 expires_at 已过的未完成会话。</summary>
    public int PurgeExpired(long? now = null)
    {
        long t = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            int before = _sessions.Count;
            foreach (var kv in _sessions.Where(kv =>
                kv.Value.State is not (TransferState.Committed or TransferState.Aborted)
                && kv.Value.Offer.ExpiresAt is { } exp && t > exp).ToList())
                _sessions.Remove(kv.Key);
            return before - _sessions.Count;
        }
    }

    /// <summary>流式计算文件 SHA-256（供 offer/commit 前使用，不加载整文件到内存）。</summary>
    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, useAsync: true);
        return await ComputeSha256Async(fs, ct).ConfigureAwait(false);
    }

    public static async Task<string> ComputeSha256Async(Stream stream, CancellationToken ct = default)
    {
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
