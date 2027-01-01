using System.Text.Json.Serialization;

namespace Rlrs.Protocol;

/// <summary>
/// RLRS-Protocol v1.0.0 规范常量（对应 SPEC.md §2/§3/§4/§5/§8/§11）。
/// </summary>
public static class ProtocolConstants
{
    public const string Version = "1.0";
    public const string ControlPath = "/rlrs";
    public const string MdnsService = "_rlrs._udp.local";
    public const int DiscoveryUdpPort = 47624;
    public const int MaxFrameBytes = 1024 * 1024;
    public const int DefaultChunkSize = 262144;
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    public const int HeartbeatMaxMisses = 3;
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);
    public const int DefaultRequestTtlSeconds = 30;

    /// <summary>Pumice 服务表：Brain 汇流与生态 14 项控制面前缀。</summary>
    public const string HubService = "rlrs";
    public const string AppServicePrefix = "rlrs.";
    public const string TransferServicePrefix = "xfer.";
    public const int MaxServiceNameBytes = 255;
}

/// <summary>统一 JSON 序列化选项：snake_case、忽略 null、忽略未知可选字段（SPEC §11.2）。</summary>
public static class ProtocolJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = Create();

    private static System.Text.Json.JsonSerializerOptions Create()
    {
        var o = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip,
            WriteIndented = false,
        };
        return o;
    }

    public static string Serialize<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => System.Text.Json.JsonSerializer.Deserialize<T>(json, Options);

    public static System.Text.Json.JsonElement ToElement(object? value)
        => value is null
            ? default
            : System.Text.Json.JsonSerializer.SerializeToElement(value, Options);
}
