using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rlrs.Protocol;

public static class MessageTypes
{
    public const string Request = "request";
    public const string Response = "response";
    public const string Event = "event";
    public const string Announce = "announce";
}

public static class ResponseStatuses
{
    public const string Ok = "ok";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Error = "error";
}

public static class AnnounceStatuses
{
    public const string Online = "online";
    public const string Busy = "busy";
    public const string Degraded = "degraded";
    public const string Offline = "offline";
}

/// <summary>消息端点：{app_id, device_id?, instance_id?}（Schema $defs.endpoint）。</summary>
public sealed class Endpoint
{
    [JsonPropertyName("app_id")]
    public string AppId { get; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; }

    [JsonPropertyName("instance_id")]
    public string? InstanceId { get; }

    [JsonConstructor]
    public Endpoint(string appId, string? deviceId = null, string? instanceId = null)
    {
        if (!AppIds.IsValid(appId))
            throw new ArgumentException($"app_id 不在 14 项生态注册表内：{appId}", nameof(appId));
        if (deviceId is not null && !Guid.TryParse(deviceId, out _))
            throw new ArgumentException($"device_id 必须是 UUID v4：{deviceId}", nameof(deviceId));
        if (instanceId is not null && !Guid.TryParse(instanceId, out _))
            throw new ArgumentException($"instance_id 必须是 UUID v4：{instanceId}", nameof(instanceId));
        AppId = appId;
        DeviceId = deviceId;
        InstanceId = instanceId;
    }

    public bool Matches(string appId, string? deviceId = null)
        => string.Equals(AppId, appId, StringComparison.Ordinal)
           && (deviceId is null || string.Equals(DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>请求鉴权字段（Schema $defs.auth）。</summary>
public sealed record AuthInfo(
    string? Token = null,
    string? Nonce = null,
    string? Sig = null,
    string? EntryDigest = null,
    string? PublicDigest = null);

/// <summary>发现广播中的 QUIC 方向能力位（SPEC §3.6）。</summary>
public sealed record LinkCapability(bool CanInitiateQuic, bool CanHostQuic);

/// <summary>
/// 统一协议信封：覆盖 request / response / event / announce 四类消息。
/// 顶层兼容 Schema Draft 2020-12；未知可选字段反序列化时跳过（SPEC §11.2）。
/// </summary>
public sealed class ProtocolMessage
{
    [JsonPropertyName("v")]
    public string V { get; set; } = ProtocolConstants.Version;

    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("D");

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("from")]
    public Endpoint? From { get; set; }

    [JsonPropertyName("to")]
    public Endpoint? To { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; set; }

    [JsonPropertyName("error")]
    public ProtocolError? Error { get; set; }

    [JsonPropertyName("auth")]
    public AuthInfo? Auth { get; set; }

    [JsonPropertyName("via")]
    public List<Endpoint>? Via { get; set; }

    [JsonPropertyName("ts")]
    public long? Ts { get; set; }

    [JsonPropertyName("ttl")]
    public int? Ttl { get; set; }

    // 发现广播（announce）字段
    [JsonPropertyName("app_id")]
    public string? AppId { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("instance_id")]
    public string? InstanceId { get; set; }

    [JsonPropertyName("ip")]
    public string? Ip { get; set; }

    [JsonPropertyName("port")]
    public int? Port { get; set; }

    [JsonPropertyName("protocol_version")]
    public string? ProtocolVersion { get; set; }

    [JsonPropertyName("app_version")]
    public string? AppVersion { get; set; }

    [JsonPropertyName("capabilities")]
    public List<string>? Capabilities { get; set; }

    [JsonPropertyName("pending_capabilities")]
    public List<string>? PendingCapabilities { get; set; }

    [JsonPropertyName("trust_required")]
    public bool? TrustRequired { get; set; }

    [JsonPropertyName("link")]
    public LinkCapability? Link { get; set; }

    [JsonIgnore]
    public string EffectiveType
        => Type ?? (Status is not null ? MessageTypes.Response : MessageTypes.Request);

    /// <summary>解析并做信封级校验；主版本不兼容返回 E_UNSUPPORTED_VERSION。</summary>
    public static ProtocolMessage? Parse(string json, out ProtocolError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > ProtocolConstants.MaxFrameBytes)
        {
            error = new ProtocolError(ErrorCodes.InvalidParams, "控制面单帧为空或超过 1 MiB");
            return null;
        }
        ProtocolMessage? msg;
        try { msg = ProtocolJson.Deserialize<ProtocolMessage>(json); }
        catch (JsonException ex)
        {
            error = new ProtocolError(ErrorCodes.InvalidParams, "JSON 解析失败：" + ex.Message);
            return null;
        }
        if (msg is null)
        {
            error = new ProtocolError(ErrorCodes.InvalidParams, "消息体不是合法对象");
            return null;
        }
        var vErr = msg.Validate();
        if (vErr is not null) { error = vErr; return null; }
        return msg;
    }

    public ProtocolError? Validate()
    {
        if (V != ProtocolConstants.Version)
            return new ProtocolError(ErrorCodes.UnsupportedVersion, $"协议版本 {V} 不兼容，期望 {ProtocolConstants.Version}");
        if (!Guid.TryParse(Id, out _))
            return new ProtocolError(ErrorCodes.InvalidParams, "id 必须是 UUID v4");
        switch (EffectiveType)
        {
            case MessageTypes.Request:
                if (From is null || To is null || !ActionNames.IsValid(Action) || Params is null)
                    return new ProtocolError(ErrorCodes.InvalidParams, "请求必须包含 from、to、合法 action 与 params");
                if (Ttl is < 1)
                    return new ProtocolError(ErrorCodes.InvalidParams, "ttl 必须为正整数");
                return null;
            case MessageTypes.Response:
                if (Status is not ResponseStatuses.Ok and not ResponseStatuses.Accepted
                    and not ResponseStatuses.Rejected and not ResponseStatuses.Error)
                    return new ProtocolError(ErrorCodes.InvalidParams, "非法响应 status");
                return null;
            case MessageTypes.Event:
                if (From is null || !ActionNames.IsValid(Action) || Params is null)
                    return new ProtocolError(ErrorCodes.InvalidParams, "事件必须包含 from、合法 action 与 params");
                return null;
            case MessageTypes.Announce:
                if (AppId is null || !AppIds.IsValid(AppId) || DeviceId is null
                    || Ip is null || Port is null || Capabilities is null)
                    return new ProtocolError(ErrorCodes.InvalidParams, "发现广播字段不完整或 app_id 非法");
                return null;
            default:
                return new ProtocolError(ErrorCodes.InvalidParams, $"未知消息类型：{Type}");
        }
    }

    public static ProtocolMessage Request(
        Endpoint from, Endpoint to, string action, object? parameters = null,
        AuthInfo? auth = null, int ttl = ProtocolConstants.DefaultRequestTtlSeconds,
        string? id = null, IEnumerable<Endpoint>? via = null, long? ts = null)
    {
        if (!ActionNames.IsValid(action))
            throw new ArgumentException($"非法 action：{action}", nameof(action));
        return new ProtocolMessage
        {
            Type = MessageTypes.Request,
            Id = id ?? Guid.NewGuid().ToString("D"),
            From = from,
            To = to,
            Action = action,
            Params = ProtocolJson.ToElement(parameters ?? new Dictionary<string, object?>()),
            Auth = auth,
            Ttl = ttl,
            Via = via?.ToList(),
            Ts = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
    }

    public static ProtocolMessage Response(
        string id, string status, object? result = null, ProtocolError? error = null)
        => new()
        {
            Type = MessageTypes.Response,
            Id = id,
            Status = status,
            Result = result is null ? null : ProtocolJson.ToElement(result),
            Error = error,
        };

    public static ProtocolMessage ErrorResponse(string id, ProtocolError error)
        => Response(id, ResponseStatuses.Error, error: error);

    public static ProtocolMessage Event(Endpoint from, string action, object? parameters = null, long? ts = null)
    {
        if (!ActionNames.IsValid(action))
            throw new ArgumentException($"非法 action：{action}", nameof(action));
        return new ProtocolMessage
        {
            Type = MessageTypes.Event,
            Id = Guid.NewGuid().ToString("D"),
            From = from,
            Action = action,
            Params = ProtocolJson.ToElement(parameters ?? new Dictionary<string, object?>()),
            Ts = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
    }

    public static ProtocolMessage Announce(
        Endpoint endpoint, string ip, int port, IReadOnlyList<string> capabilities,
        string appVersion = "0.0.0", string status = AnnounceStatuses.Online,
        bool trustRequired = true, LinkCapability? link = null,
        IReadOnlyList<string>? pendingCapabilities = null, int ttl = 30)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new ProtocolMessage
        {
            Type = MessageTypes.Announce,
            Id = Guid.NewGuid().ToString("D"),
            AppId = endpoint.AppId,
            DeviceId = endpoint.DeviceId,
            InstanceId = endpoint.InstanceId,
            Ip = ip,
            Port = port,
            ProtocolVersion = ProtocolConstants.Version,
            AppVersion = appVersion,
            Capabilities = capabilities.ToList(),
            PendingCapabilities = pendingCapabilities?.ToList(),
            Status = status,
            TrustRequired = trustRequired,
            Link = link,
            Ttl = ttl,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
    }

    public T? ReadParams<T>() where T : class
        => Params is { ValueKind: JsonValueKind.Object } p ? p.Deserialize<T>(ProtocolJson.Options) : null;

    public T? ReadResult<T>() where T : class
        => Result is { ValueKind: JsonValueKind.Object } r ? r.Deserialize<T>(ProtocolJson.Options) : null;
}
