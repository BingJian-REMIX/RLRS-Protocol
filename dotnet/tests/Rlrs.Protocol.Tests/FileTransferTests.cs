using System.Text;
using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class FileTransferTests
{
    private static readonly Endpoint Agate = new(AppIds.Agate, "11111111-2222-4333-8444-555555555555");
    private static readonly Endpoint Chert = new(AppIds.Chert, "11111111-2222-4333-8444-555555555555");

    private static readonly string Sha = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static ProtocolMessage FileMsg(string action, object p)
        => ProtocolMessage.Request(Agate, Chert, action, p);

    [Fact]
    public void 完整状态机offer_accept_commit成功()
    {
        var mgr = new FileTransferManager();
        Guid id = Guid.NewGuid();
        var offer = new FileOfferParams(id, "modpack.zip", 1024, Sha, "application/zip", 262144, "push",
            DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds());

        var (s1, r1, e1) = mgr.Handle(FileMsg(ActionNames.FileOffer, offer));
        Assert.Equal(ResponseStatuses.Accepted, s1);
        Assert.Null(e1);
        Assert.Contains("xfer." + id.ToString("D"), r1!.ToString()!);
        Assert.Equal(TransferState.Offered, mgr.Get(id)!.State);

        var (s2, _, e2) = mgr.Handle(FileMsg(ActionNames.FileAccept, new FileAcceptParams(id, true, 0)));
        Assert.Equal(ResponseStatuses.Ok, s2);
        Assert.Null(e2);
        Assert.Equal(TransferState.Accepted, mgr.Get(id)!.State);

        var (s3, _, e3) = mgr.Handle(FileMsg(ActionNames.FileCommit, new FileCommitParams(id, Sha, 1024)));
        Assert.Equal(ResponseStatuses.Ok, s3);
        Assert.Null(e3);
        Assert.Equal(TransferState.Committed, mgr.Get(id)!.State);
    }

    [Fact]
    public void 哈希不一致返回E_HASH_MISMATCH且拒绝时返回E_TRANSFER_REJECTED()
    {
        var mgr = new FileTransferManager();
        Guid id1 = Guid.NewGuid(), id2 = Guid.NewGuid();
        long exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        mgr.Handle(FileMsg(ActionNames.FileOffer, new FileOfferParams(id1, "a.bin", 100, Sha, ExpiresAt: exp)));
        mgr.Handle(FileMsg(ActionNames.FileAccept, new FileAcceptParams(id1, true, 0)));
        var (status, _, err) = mgr.Handle(FileMsg(ActionNames.FileCommit,
            new FileCommitParams(id1, new string('0', 64), 100)));
        Assert.Equal(ResponseStatuses.Error, status);
        Assert.Equal(ErrorCodes.HashMismatch, err!.Code);

        mgr.Handle(FileMsg(ActionNames.FileOffer, new FileOfferParams(id2, "b.bin", 100, Sha, ExpiresAt: exp)));
        var (s2, _, e2) = mgr.Handle(FileMsg(ActionNames.FileAccept, new FileAcceptParams(id2, false, Reason: "user cancelled")));
        Assert.Equal(ResponseStatuses.Rejected, s2);
        Assert.Equal(ErrorCodes.TransferRejected, e2!.Code);
        Assert.Equal(TransferState.Aborted, mgr.Get(id2)!.State);
    }

    [Fact]
    public void Abort与过期回收工作正常()
    {
        var mgr = new FileTransferManager();
        Guid id = Guid.NewGuid();
        long past = DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeSeconds();
        mgr.Handle(FileMsg(ActionNames.FileOffer, new FileOfferParams(id, "old.bin", 10, Sha, ExpiresAt: past)));
        Assert.Equal(1, mgr.PurgeExpired());
        Assert.Empty(mgr.Sessions);

        long exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        mgr.Handle(FileMsg(ActionNames.FileOffer, new FileOfferParams(id, "new.bin", 10, Sha, ExpiresAt: exp)));
        var (status, _, err) = mgr.Handle(FileMsg(ActionNames.FileAbort, new FileAbortParams(id, "cancelled")));
        Assert.Equal(ResponseStatuses.Ok, status);
        Assert.Null(err);
        Assert.Equal(TransferState.Aborted, mgr.Get(id)!.State);
    }

    [Fact]
    public async Task ComputeSha256Async与规范示例一致()
    {
        byte[] data = Encoding.UTF8.GetBytes("hello");
        await using var ms = new MemoryStream(data);
        string hash = await FileTransferManager.ComputeSha256Async(ms);
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
        Assert.True(FileTransferSession.IsSha256(hash));
        Assert.False(FileTransferSession.IsSha256("short"));
    }
}
