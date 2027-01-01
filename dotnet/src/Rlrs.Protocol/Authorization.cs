using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rlrs.Protocol;

/// <summary>权限分级（SPEC §9）：L0 免授权、L1 信任+首次确认、L2 信任+逐次确认+Lithic 令牌。</summary>
public enum AccessLevel
{
    L0 = 0,
    L1 = 1,
    L2 = 2,
}

/// <summary>Lithic 应用层签名器抽象，直接对应 Lithic.Core `IIdentitySigner` 的两个方法。</summary>
public interface IChallengeSigner
{
    Task<string> ExportPublicDigestAsync(string entryId, CancellationToken ct = default);
    Task<string> SignChallengeAsync(string entryId, string nonce, CancellationToken ct = default);
}

/// <summary>用户显式授权回调：L1 首次确认、L2 逐次确认。</summary>
public interface IUserConsent
{
    Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct = default);
}

public sealed record AuthChallenge(string Nonce, string DeviceId, long IssuedAt, long ExpiresAt);

public sealed record AuthToken(
    string AppId, string DeviceId, IReadOnlyList<string> Capabilities,
    AccessLevel Level, long Exp, string Nonce);

/// <summary>应用层令牌签发/验签（SPEC §6.2），可由 Lithic 实现替换。</summary>
public interface ITokenAuthority
{
    AuthChallenge CreateChallenge(string deviceId, TimeSpan? validity = null);
    bool ConsumeChallenge(AuthChallenge challenge, AuthInfo verify, IChallengeSigner signer, out string? error);
    string IssueToken(AuthToken token);
    AuthToken? ValidateToken(string encoded);
}

public sealed class DefaultTokenAuthority : ITokenAuthority
{
    private readonly byte[] _key;
    private readonly TimeSpan _challengeTtl;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _usedNonces = new(StringComparer.Ordinal);
    private long _lastSweep;

    public DefaultTokenAuthority(byte[]? key = null, TimeSpan? challengeTtl = null)
    {
        _key = key ?? RandomNumberGenerator.GetBytes(32);
        _challengeTtl = challengeTtl ?? TimeSpan.FromMinutes(5);
        _lastSweep = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public AuthChallenge CreateChallenge(string deviceId, TimeSpan? validity = null)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long ttl = (long)(validity ?? _challengeTtl).TotalSeconds;
        return new AuthChallenge(Guid.NewGuid().ToString("N"), deviceId, now, now + ttl);
    }

    /// <summary>
    /// 校验 auth.verify：nonce 一次有效、未过期、Lithic 签名与公钥摘要匹配，通过后消费 nonce。
    /// </summary>
    public bool ConsumeChallenge(AuthChallenge challenge, AuthInfo verify, IChallengeSigner signer, out string? error)
    {
        error = null;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now > challenge.ExpiresAt || challenge.ExpiresAt - challenge.IssuedAt <= 0)
        {
            error = "challenge 已过期";
            return false;
        }
        if (string.IsNullOrEmpty(verify.EntryDigest) || string.IsNullOrEmpty(verify.PublicDigest) || string.IsNullOrEmpty(verify.Sig))
        {
            error = "auth.verify 缺少 entry_digest / public_digest / sig";
            return false;
        }
        if (!string.Equals(verify.Nonce, challenge.Nonce, StringComparison.Ordinal))
        {
            error = "nonce 不匹配";
            return false;
        }
        lock (_gate)
        {
            Sweep(now);
            if (!_usedNonces.TryAdd(challenge.Nonce, now + 60))
            {
                error = "nonce 已使用（防重放）";
                return false;
            }
        }
        try
        {
            string expectedDigest = signer.ExportPublicDigestAsync(verify.EntryDigest).GetAwaiter().GetResult();
            if (!string.Equals(expectedDigest, verify.PublicDigest, StringComparison.Ordinal))
            {
                error = "公钥摘要不匹配";
                return false;
            }
            string expectedSig = signer.SignChallengeAsync(verify.EntryDigest, challenge.Nonce).GetAwaiter().GetResult();
            if (!string.Equals(expectedSig, verify.Sig, StringComparison.Ordinal))
            {
                error = "challenge 签名校验失败";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "Lithic 签名器调用失败：" + ex.Message;
            return false;
        }
    }

    public string IssueToken(AuthToken token)
    {
        byte[] body = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(token));
        string payload = Base64Url(body);
        string sig = Base64Url(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload)));
        return payload + "." + sig;
    }

    public AuthToken? ValidateToken(string encoded)
    {
        int dot = encoded.IndexOf('.');
        if (dot <= 0) return null;
        string payload = encoded[..dot];
        string sig = encoded[(dot + 1)..];
        byte[] expected = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload));
        byte[] actual;
        try { actual = FromBase64Url(sig); }
        catch { return null; }
        if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return null;

        try
        {
            var token = ProtocolJson.Deserialize<AuthToken>(Encoding.UTF8.GetString(FromBase64Url(payload)));
            if (token is null) return null;
            if (token.Exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
            if (!AppIds.IsValid(token.AppId)) return null;
            return token;
        }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }

    private void Sweep(long now)
    {
        if (now - _lastSweep < 300) return;
        _lastSweep = now;
        foreach (var kv in _usedNonces.Where(kv => kv.Value < now).ToList()) _usedNonces.Remove(kv.Key);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64Url(string s)
    {
        string t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        return Convert.FromBase64String(t);
    }
}

/// <summary>本地信任名单 + 用户授权策略（SPEC §6.3 / §9）。</summary>
public sealed class TrustPolicy
{
    private readonly object _gate = new();
    private readonly HashSet<string> _trusted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _l1Granted = new(StringComparer.OrdinalIgnoreCase);
    private readonly IUserConsent? _consent;
    private readonly TimeSpan _l1GrantDuration;

    public TrustPolicy(IUserConsent? consent = null, TimeSpan? l1GrantDuration = null)
    {
        _consent = consent;
        _l1GrantDuration = l1GrantDuration ?? TimeSpan.FromDays(7);
    }

    public void Trust(string appId, string deviceId)
    {
        if (!AppIds.IsValid(appId)) throw new ArgumentException("非法 app_id", nameof(appId));
        if (!Guid.TryParse(deviceId, out _)) throw new ArgumentException("非法 device_id", nameof(deviceId));
        lock (_gate) _trusted.Add($"{deviceId}|{appId}");
    }

    public void Untrust(string appId, string deviceId)
    {
        lock (_gate)
        {
            _trusted.Remove($"{deviceId}|{appId}");
            foreach (var k in _l1Granted.Keys.Where(k => k.StartsWith($"{deviceId}|{appId}|", StringComparison.OrdinalIgnoreCase)).ToList())
                _l1Granted.Remove(k);
        }
    }

    public bool IsTrusted(Endpoint caller)
        => caller.DeviceId is not null && _trusted.Contains($"{caller.DeviceId}|{caller.AppId}");

    /// <summary>返回授权结果的协议错误；null 表示允许执行。</summary>
    public ProtocolError? Check(Endpoint caller, string action, AccessLevel level, CancellationToken ct = default)
    {
        if (level == AccessLevel.L0) return null;
        if (caller.DeviceId is null)
            return new ProtocolError(ErrorCodes.AuthRequired, "L1/L2 请求必须携带 device_id");

        string key = $"{caller.DeviceId}|{caller.AppId}|{action}";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (level == AccessLevel.L1)
        {
            lock (_gate)
                if (_l1Granted.TryGetValue(key, out var until) && until > now) return null;
        }

        if (!IsTrusted(caller))
            return new ProtocolError(ErrorCodes.Forbidden, $"{caller.AppId} 不在本机信任名单内");

        if (_consent is null)
            return new ProtocolError(ErrorCodes.AuthRequired, "该操作需要用户显式授权，但未配置 IUserConsent");

        bool ok = _consent.AuthorizeAsync(caller, action, level, ct).GetAwaiter().GetResult();
        if (!ok)
            return new ProtocolError(ErrorCodes.Forbidden, "用户拒绝授权");

        if (level == AccessLevel.L1)
        {
            lock (_gate) _l1Granted[key] = now + (long)_l1GrantDuration.TotalSeconds;
        }
        // L2 每次都需要用户确认，不做缓存
        return null;
    }
}

/// <summary>
/// 请求统一鉴权管线：版本、TTL、目标、能力声明、权限级别、令牌与信任授权。
/// </summary>
public sealed class RequestAuthorizer
{
    private readonly CapabilityRegistry _registry;
    private readonly ITokenAuthority _tokens;
    private readonly TrustPolicy _trust;

    public RequestAuthorizer(ITokenAuthority? tokens = null, TrustPolicy? trust = null, CapabilityRegistry? registry = null)
    {
        _tokens = tokens ?? new DefaultTokenAuthority();
        _trust = trust ?? new TrustPolicy();
        _registry = registry ?? CapabilityRegistry.Default;
    }

    public ITokenAuthority Tokens => _tokens;
    public TrustPolicy Trust => _trust;
    public CapabilityRegistry Registry => _registry;

    public AccessLevel GetRequiredLevel(string action) => _registry.GetRequiredLevel(action);

    public ProtocolError? Authorize(
        ProtocolMessage message,
        Endpoint localEndpoint,
        IReadOnlyCollection<string> declaredCapabilities,
        CancellationToken ct = default)
    {
        if (message.EffectiveType != MessageTypes.Request)
            return new ProtocolError(ErrorCodes.InvalidParams, "只授权请求消息");
        if (message.From is null || message.To is null || message.Action is null)
            return new ProtocolError(ErrorCodes.InvalidParams, "请求缺少 from/to/action");

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (message.Ts is { } ts && message.Ttl is { } ttl && now > ts + ttl)
            return new ProtocolError(ErrorCodes.Timeout, "请求 ttl 已过期");
        if (!message.To.Matches(localEndpoint.AppId, localEndpoint.DeviceId))
            return new ProtocolError(ErrorCodes.NotFound, "目标端点不匹配本机");
        if (!ActionNames.IsValid(message.Action))
            return new ProtocolError(ErrorCodes.InvalidParams, $"非法 action：{message.Action}");

        var level = GetRequiredLevel(message.Action);

        // 业务能力不得预声明未实现（SPEC §5.3）
        bool isBusinessCapability = message.Action.Contains('.') && message.Action != ActionNames.AuthChallenge
            && message.Action != ActionNames.AuthVerify;
        if (isBusinessCapability && !declaredCapabilities.Contains(message.Action, StringComparer.Ordinal))
            return new ProtocolError(ErrorCodes.CapabilityMissing, "被叫方未声明该 action 能力：" + message.Action);

        if (level == AccessLevel.L0) return null;

        var tokenStr = message.Auth?.Token;
        if (string.IsNullOrEmpty(tokenStr))
            return new ProtocolError(ErrorCodes.AuthRequired, "缺少 lithic 签发的 auth.token");
        var token = _tokens.ValidateToken(tokenStr!);
        if (token is null)
            return new ProtocolError(ErrorCodes.AuthFailed, "令牌签名无效或已过期");
        if (!string.Equals(token.AppId, message.From.AppId, StringComparison.Ordinal)
            || (message.From.DeviceId is not null && !string.Equals(token.DeviceId, message.From.DeviceId, StringComparison.OrdinalIgnoreCase)))
            return new ProtocolError(ErrorCodes.AuthFailed, "令牌身份与请求 from 不一致");
        if (token.Level < level)
            return new ProtocolError(ErrorCodes.Forbidden, $"令牌权限 {token.Level} 低于所需 {level}");
        if (token.Capabilities.Count > 0 && !token.Capabilities.Contains(message.Action, StringComparer.Ordinal))
            return new ProtocolError(ErrorCodes.Forbidden, $"令牌未授权 action：{message.Action}");

        return _trust.Check(message.From, message.Action, level, ct);
    }
}
