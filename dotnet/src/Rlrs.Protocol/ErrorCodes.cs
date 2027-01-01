namespace Rlrs.Protocol;

/// <summary>12 个规范错误码（SPEC §4.4、Schema $defs.error）。</summary>
public static class ErrorCodes
{
    public const string AuthRequired = "E_AUTH_REQUIRED";
    public const string AuthFailed = "E_AUTH_FAILED";
    public const string Forbidden = "E_FORBIDDEN";
    public const string CapabilityMissing = "E_CAPABILITY_MISSING";
    public const string NotFound = "E_NOT_FOUND";
    public const string InvalidParams = "E_INVALID_PARAMS";
    public const string Busy = "E_BUSY";
    public const string Timeout = "E_TIMEOUT";
    public const string TransferRejected = "E_TRANSFER_REJECTED";
    public const string HashMismatch = "E_HASH_MISMATCH";
    public const string UnsupportedVersion = "E_UNSUPPORTED_VERSION";
    public const string RouteNotFound = "E_ROUTE_NOT_FOUND";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        AuthRequired, AuthFailed, Forbidden, CapabilityMissing, NotFound, InvalidParams,
        Busy, Timeout, TransferRejected, HashMismatch, UnsupportedVersion, RouteNotFound,
    };
}

public sealed class ProtocolError
{
    public string Code { get; }
    public string Message { get; }
    public object? Detail { get; }

    public ProtocolError(string code, string message, object? detail = null)
    {
        if (!ErrorCodes.All.Contains(code))
            throw new ArgumentException($"未知协议错误码：{code}", nameof(code));
        Code = code;
        Message = message;
        Detail = detail;
    }
}

public sealed class ProtocolException : Exception
{
    public string Code { get; }

    public ProtocolException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        if (!ErrorCodes.All.Contains(code))
            throw new ArgumentException($"未知协议错误码：{code}", nameof(code));
        Code = code;
    }

    public ProtocolError ToError() => new(Code, Message);
}
