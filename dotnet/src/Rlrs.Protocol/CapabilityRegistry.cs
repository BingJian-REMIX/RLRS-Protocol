using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rlrs.Protocol;

/// <summary>
/// 机器可读能力注册表的只读视图（registry/capabilities.json，随程序集内嵌）。
/// 提供 action 权限级别、app 能力清单、能力提供者与 12 条联动映射查询。
/// </summary>
public sealed class CapabilityRegistry
{
    private readonly Dictionary<string, AccessLevel> _actionLevels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _appCapabilities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _capabilityProviders = new(StringComparer.Ordinal);

    public static CapabilityRegistry Default { get; } = LoadEmbedded();

    public IReadOnlyList<RegistryApp> Apps { get; }
    public IReadOnlyList<RegistryLink> EcosystemLinks { get; }
    public IReadOnlyList<string> ErrorCodesList { get; }
    public IReadOnlyList<string> Excluded { get; }

    public CapabilityRegistry(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Apps = ReadList(root, "apps", e => new RegistryApp(
            e.GetProperty("number").GetInt32(),
            e.GetProperty("app_id").GetString()!,
            e.GetProperty("name").GetString()!,
            e.GetProperty("layer").GetString()!,
            e.GetProperty("status").GetString()!,
            e.TryGetProperty("version", out var v) ? v.GetString() : null));

        Excluded = ReadList(root, "excluded", e => e.GetString()!);
        ErrorCodesList = ReadList(root, "error_codes", e => e.GetString()!);

        foreach (var group in new[] { "core_actions", "file_transfer_actions", "system_actions", "brain_reserved_high_privilege" })
        {
            if (!root.TryGetProperty(group, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
                _actionLevels[item.GetProperty("action").GetString()!] = ParseLevel(item.GetProperty("level").GetString()!);
        }

        // capabilities 组同时给出 capability 与 provider，是能力声明与权限级别的权威来源
        if (root.TryGetProperty("capabilities", out var caps))
        {
            foreach (var item in caps.EnumerateArray())
            {
                string cap = item.GetProperty("capability").GetString()!;
                var level = ParseLevel(item.GetProperty("level").GetString()!);
                _actionLevels[cap] = level;
                if (item.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String)
                {
                    Add(_appCapabilities, p.GetString()!, cap);
                    Add(_capabilityProviders, cap, p.GetString()!);
                }
            }
        }

        EcosystemLinks = ReadList(root, "ecosystem_links", e => new RegistryLink(
            e.GetProperty("id").GetInt32(),
            e.GetProperty("caller").GetString()!,
            e.GetProperty("callee").GetString()!,
            e.GetProperty("action").GetString()!));
    }

    /// <summary>查询 action 的最低权限级别；未知业务 action 默认 L1（不得当作 L0 放行）。</summary>
    public AccessLevel GetRequiredLevel(string action)
        => _actionLevels.TryGetValue(action, out var level) ? level : AccessLevel.L1;

    public bool IsKnownAction(string action) => _actionLevels.ContainsKey(action);

    /// <summary>查询指定 app 在注册表中登记的能力（provider 语义）。</summary>
    public IReadOnlyList<string> GetDeclaredCapabilities(string appId)
        => _appCapabilities.TryGetValue(appId, out var list) ? list : Array.Empty<string>();

    public IReadOnlyList<string> GetProviders(string capability)
        => _capabilityProviders.TryGetValue(capability, out var list) ? list : Array.Empty<string>();

    private static AccessLevel ParseLevel(string s) => s switch
    {
        "L0" => AccessLevel.L0,
        "L1" => AccessLevel.L1,
        "L2" => AccessLevel.L2,
        _ => throw new FormatException($"未知权限级别：{s}"),
    };

    private static List<T> ReadList<T>(JsonElement root, string name, Func<JsonElement, T> map)
    {
        var result = new List<T>();
        if (root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray()) result.Add(map(e));
        return result;
    }

    private static void Add(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
        if (!list.Contains(value, StringComparer.Ordinal)) list.Add(value);
    }

    private static CapabilityRegistry LoadEmbedded()
    {
        var asm = typeof(CapabilityRegistry).Assembly;
        using var stream = asm.GetManifestResourceStream("Rlrs.Protocol.registry.capabilities.json")
            ?? throw new InvalidOperationException("内嵌注册表 Rlrs.Protocol.registry.capabilities.json 缺失");
        using var reader = new StreamReader(stream);
        return new CapabilityRegistry(reader.ReadToEnd());
    }
}

public sealed record RegistryApp(int Number, string AppId, string Name, string Layer, string Status, string? Version);
public sealed record RegistryLink(int Id, string Caller, string Callee, string Action);
