using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class CapabilityAndAuthTests
{
    private static readonly string Device = "11111111-2222-4333-8444-555555555555";
    private static readonly Endpoint Agate = new(AppIds.Agate, Device, Guid.NewGuid().ToString("D"));
    private static readonly Endpoint Chert = new(AppIds.Chert, Device, Guid.NewGuid().ToString("D"));

    private sealed class FakeSigner : IChallengeSigner
    {
        public string Digest { get; set; } = "digest-agate";
        public string Sig { get; set; } = "sig-ok";
        public Task<string> ExportPublicDigestAsync(string entryId, CancellationToken ct = default) => Task.FromResult(Digest);
        public Task<string> SignChallengeAsync(string entryId, string nonce, CancellationToken ct = default) => Task.FromResult(Sig);
    }

    private sealed class AlwaysConsent : IUserConsent
    {
        public int Calls;
        public bool Grant = true;
        public Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Grant);
        }
    }

    [Fact]
    public void 内嵌注册表覆盖14项应用12条联动与12个错误码()
    {
        var reg = CapabilityRegistry.Default;
        Assert.Equal(14, reg.Apps.Count);
        Assert.Equal(12, reg.EcosystemLinks.Count);
        Assert.Equal(12, reg.ErrorCodesList.Count);
        Assert.Contains("Cobalt", reg.Excluded);
        Assert.Equal(AccessLevel.L0, reg.GetRequiredLevel("PING"));
        Assert.Equal(AccessLevel.L1, reg.GetRequiredLevel("basalt.mountImage"));
        Assert.Equal(AccessLevel.L2, reg.GetRequiredLevel("EXEC_COMMAND"));
        Assert.Equal(AccessLevel.L2, reg.GetRequiredLevel("stratic.commitPush"));
        Assert.Equal(AccessLevel.L1, reg.GetRequiredLevel("unknown.action")); // 未知不降级为 L0
        Assert.Contains(AppIds.Basalt, reg.GetProviders("basalt.mountImage"));
        Assert.Contains("basalt.mountImage", reg.GetDeclaredCapabilities(AppIds.Basalt));
    }

    [Fact]
    public void 内嵌注册表收录Rhyolite自有能力与权限级别()
    {
        var reg = CapabilityRegistry.Default;
        string[] l1 =
        [
            "rhyolite.listSandboxes", "rhyolite.getSandbox", "rhyolite.scan",
            "rhyolite.status", "rhyolite.stopSandbox",
        ];
        foreach (var action in l1)
        {
            Assert.True(reg.IsKnownAction(action), action);
            Assert.Equal(AccessLevel.L1, reg.GetRequiredLevel(action));
            Assert.Contains(AppIds.Rhyolite, reg.GetProviders(action));
            Assert.Contains(action, reg.GetDeclaredCapabilities(AppIds.Rhyolite));
        }
        Assert.True(reg.IsKnownAction("rhyolite.runSandbox"));
        Assert.Equal(AccessLevel.L2, reg.GetRequiredLevel("rhyolite.runSandbox"));
        Assert.Contains(AppIds.Rhyolite, reg.GetProviders("rhyolite.runSandbox"));
        Assert.Equal(6, reg.GetDeclaredCapabilities(AppIds.Rhyolite).Count);
    }

    [Fact]
    public void 令牌签发验签过期与篡改()
    {
        var authority = new DefaultTokenAuthority();
        var token = new AuthToken(AppIds.Agate, Device, ["chert.installModpack"], AccessLevel.L2,
            DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(), "nonce-1");
        string encoded = authority.IssueToken(token);
        var parsed = authority.ValidateToken(encoded);
        Assert.NotNull(parsed);
        Assert.Equal(AppIds.Agate, parsed!.AppId);
        Assert.Equal(AccessLevel.L2, parsed.Level);

        int dot = encoded.IndexOf('.');
        string tamperedSig = encoded[..(dot + 1)] + (encoded[dot + 1] == 'A' ? "B" : "A") + encoded[(dot + 2)..];
        Assert.Null(authority.ValidateToken(tamperedSig));
        var expired = new AuthToken(AppIds.Agate, Device, [], AccessLevel.L1,
            DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds(), "nonce-2");
        Assert.Null(authority.ValidateToken(authority.IssueToken(expired)));
    }

    [Fact]
    public void Challenge一次有效且Lithic签名不匹配拒绝()
    {
        var authority = new DefaultTokenAuthority();
        var signer = new FakeSigner();
        var challenge = authority.CreateChallenge(Device);
        var verify = new AuthInfo(EntryDigest: "e", PublicDigest: "digest-agate", Sig: "sig-ok", Nonce: challenge.Nonce);
        Assert.True(authority.ConsumeChallenge(challenge, verify, signer, out var err));
        Assert.Null(err);
        Assert.False(authority.ConsumeChallenge(challenge, verify, signer, out err));
        Assert.Contains("防重放", err);

        var c2 = authority.CreateChallenge(Device);
        var bad = new AuthInfo(EntryDigest: "e", PublicDigest: "digest-agate", Sig: "sig-bad", Nonce: c2.Nonce);
        Assert.False(authority.ConsumeChallenge(c2, bad, signer, out err));
        Assert.Contains("签名校验失败", err);
    }

    [Fact]
    public void 授权管线按L0L1L2分级校验()
    {
        var tokens = new DefaultTokenAuthority();
        var consent = new AlwaysConsent();
        var trust = new TrustPolicy(consent);
        var auth = new RequestAuthorizer(tokens, trust);
        string now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        ProtocolMessage Req(string action, AuthInfo? info = null, int ttl = 30, long? ts = null)
            => ProtocolMessage.Request(Agate, Chert, action, "{}", info, ttl, ts: ts);

        // L0 免授权
        Assert.Null(auth.Authorize(Req(ActionNames.Ping), Chert, []));
        Assert.Equal(0, consent.Calls);

        // 未声明能力 -> E_CAPABILITY_MISSING
        Assert.Equal(ErrorCodes.CapabilityMissing,
            auth.Authorize(Req("chert.installModpack"), Chert, [])?.Code);

        // L1 缺令牌 -> E_AUTH_REQUIRED
        Assert.Equal(ErrorCodes.AuthRequired,
            auth.Authorize(Req("chert.installModpack"), Chert, ["chert.installModpack"])?.Code);

        trust.Trust(AppIds.Agate, Device);
        string l1 = tokens.IssueToken(new AuthToken(AppIds.Agate, Device, ["chert.installModpack"], AccessLevel.L1,
            DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(), "n1"));
        Assert.Null(auth.Authorize(Req("chert.installModpack", new AuthInfo(Token: l1)), Chert, ["chert.installModpack"]));
        Assert.Equal(1, consent.Calls);
        // L1 首次确认缓存，不再打扰用户
        Assert.Null(auth.Authorize(Req("chert.installModpack", new AuthInfo(Token: l1)), Chert, ["chert.installModpack"]));
        Assert.Equal(1, consent.Calls);

        // L2 需要更高令牌 + 逐次授权
        string l1Only = l1;
        Assert.Equal(ErrorCodes.Forbidden,
            auth.Authorize(Req(ActionNames.ExecCommand, new AuthInfo(Token: l1Only)), Chert, [])?.Code);
        string l2 = tokens.IssueToken(new AuthToken(AppIds.Agate, Device, [ActionNames.ExecCommand], AccessLevel.L2,
            DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(), "n2"));
        Assert.Null(auth.Authorize(Req(ActionNames.ExecCommand, new AuthInfo(Token: l2)), Chert, []));
        Assert.Null(auth.Authorize(Req(ActionNames.ExecCommand, new AuthInfo(Token: l2)), Chert, []));
        Assert.Equal(3, consent.Calls); // 两次 L2 逐次确认

        // ttl 过期 / 目标不匹配
        Assert.Equal(ErrorCodes.Timeout,
            auth.Authorize(Req(ActionNames.Ping, ttl: 1, ts: long.Parse(now) - 60), Chert, [])?.Code);
        Assert.Equal(ErrorCodes.NotFound,
            auth.Authorize(Req(ActionNames.Ping), new Endpoint(AppIds.Basalt, Device), [])?.Code);
    }
}
