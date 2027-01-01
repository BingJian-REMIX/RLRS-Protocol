using System.Text;
using System.Text.Json;
using Rlrs.Protocol;
using Xunit;

namespace Rlrs.Protocol.Tests;

public sealed class EnvelopeTests
{
    private static readonly Endpoint Agate = new(AppIds.Agate, "11111111-2222-4333-8444-555555555555", "66666666-7777-4888-8999-aaaaaaaaaaaa");
    private static readonly Endpoint Chert = new(AppIds.Chert, "11111111-2222-4333-8444-555555555555");

    [Fact]
    public void 请求信封使用_snake_case_且符合规范字段()
    {
        var msg = ProtocolMessage.Request(Agate, Chert, "chert.installModpack",
            new { transfer_id = "3a7b1e04-1f2c-4d5e-8a9b-0c1d2e3f4a5b", name = "modpack.zip" },
            auth: new AuthInfo(Token: "t"), via: [Agate]);
        string json = ProtocolJson.Serialize(msg);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("1.0", root.GetProperty("v").GetString());
        Assert.Equal("request", root.GetProperty("type").GetString());
        Assert.Equal("rlrs.agate", root.GetProperty("from").GetProperty("app_id").GetString());
        Assert.Equal("rlrs.chert", root.GetProperty("to").GetProperty("app_id").GetString());
        Assert.Equal("chert.installModpack", root.GetProperty("action").GetString());
        Assert.Equal("modpack.zip", root.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal(30, root.GetProperty("ttl").GetInt32());
        Assert.Equal(1, root.GetProperty("via").GetArrayLength());
        Assert.Null(msg.Validate());
        Assert.NotNull(ProtocolMessage.Parse(json, out var err));
        Assert.Null(err);
    }

    [Fact]
    public void 主版本不兼容返回_E_UNSUPPORTED_VERSION()
    {
        string json = "{\"v\":\"2.0\",\"id\":\"" + Guid.NewGuid() + "\",\"type\":\"request\"," +
                      "\"from\":{\"app_id\":\"rlrs.agate\"},\"to\":{\"app_id\":\"rlrs.chert\"}," +
                      "\"action\":\"PING\",\"params\":{}}";
        Assert.Null(ProtocolMessage.Parse(json, out var err));
        Assert.Equal(ErrorCodes.UnsupportedVersion, err!.Code);
    }

    [Fact]
    public void 未知可选字段必须忽略且非法内容拒绝()
    {
        string json = "{\"v\":\"1.0\",\"id\":\"" + Guid.NewGuid() + "\",\"type\":\"response\"," +
                      "\"status\":\"ok\",\"result\":{},\"future_field\":123}";
        var parsed = ProtocolMessage.Parse(json, out var err);
        Assert.Null(err);
        Assert.Equal(ResponseStatuses.Ok, parsed!.Status);

        Assert.Null(ProtocolMessage.Parse("{bad", out err));
        Assert.Equal(ErrorCodes.InvalidParams, err!.Code);

        string oversized = "{\"v\":\"1.0\",\"pad\":\"" + new string('x', ProtocolConstants.MaxFrameBytes) + "\"}";
        Assert.Null(ProtocolMessage.Parse(oversized, out err));
        Assert.Equal(ErrorCodes.InvalidParams, err!.Code);
    }

    [Fact]
    public void 非法app_id与action在构造时拒绝()
    {
        Assert.Throws<ArgumentException>(() => new Endpoint("rlrs.cobalt"));
        Assert.Throws<ArgumentException>(() => new Endpoint(AppIds.Agate, "not-a-guid"));
        Assert.Throws<ArgumentException>(() => ProtocolMessage.Request(Agate, Chert, "Shell.Exec"));
        Assert.True(ActionNames.IsValid("basalt.mountImage"));
        Assert.True(ActionNames.IsValid("file.offer"));
        Assert.True(ActionNames.IsValid("file.Offer")); // Schema 允许点分后大写首字母
        Assert.True(ActionNames.IsValid("cobble.clipboard.set")); // 注册表里的多段业务 action（联动 #9）
        Assert.False(ActionNames.IsValid("File.offer"));
        Assert.False(ActionNames.IsValid("file."));
        Assert.False(ActionNames.IsValid("cobble..set"));
        Assert.False(ActionNames.IsValid("cobble.clipboard."));
    }

    [Fact]
    public void 发现广播字段完整且link能力位可序列化()
    {
        var announce = ProtocolMessage.Announce(Chert, "192.168.1.20", 8925,
            ["basalt.mountImage"], "1.9.0", link: new LinkCapability(true, false));
        Assert.Null(announce.Validate());
        string json = ProtocolJson.Serialize(announce);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("announce", doc.RootElement.GetProperty("type").GetString());
        Assert.True(doc.RootElement.GetProperty("link").GetProperty("can_initiate_quic").GetBoolean(), json);
        Assert.False(doc.RootElement.GetProperty("link").GetProperty("can_host_quic").GetBoolean(), json);
        Assert.Equal("1.0", doc.RootElement.GetProperty("protocol_version").GetString());
    }
}
