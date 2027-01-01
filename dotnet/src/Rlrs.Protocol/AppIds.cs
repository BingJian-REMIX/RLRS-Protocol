using System.Text.RegularExpressions;

namespace Rlrs.Protocol;

/// <summary>14 项生态应用固定 app_id（SPEC §2；Cobalt / CodeDaily 不得分配）。</summary>
public static partial class AppIds
{
    public const string Brain = "rlrs.brain";
    public const string Pumice = "rlrs.pumice";
    public const string Stratic = "rlrs.stratic";
    public const string Chert = "rlrs.chert";
    public const string Basalt = "rlrs.basalt";
    public const string Breccia = "rlrs.breccia";
    public const string Lapidyn = "rlrs.lapidyn";
    public const string Geode = "rlrs.geode";
    public const string Magnetite = "rlrs.magnetite";
    public const string Rhyolite = "rlrs.rhyolite";
    public const string Bedrock = "rlrs.bedrock";
    public const string Agate = "rlrs.agate";
    public const string Lithic = "rlrs.lithic";
    public const string Cobble = "rlrs.cobble";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Brain, Pumice, Stratic, Chert, Basalt, Breccia, Lapidyn, Geode,
        Magnetite, Rhyolite, Bedrock, Agate, Lithic, Cobble,
    };

    public static bool IsValid(string? appId) => appId is not null && All.Contains(appId);

    public static string? Slug(string? appId)
        => appId is not null && appId.StartsWith(ProtocolConstants.AppServicePrefix, StringComparison.Ordinal)
            ? appId[ProtocolConstants.AppServicePrefix.Length..]
            : null;

    public static string ForApp(string appId)
        => IsValid(appId) ? appId : throw new ArgumentException($"app_id 不在 14 项生态注册表内：{appId}", nameof(appId));
}

/// <summary>Action / capability 命名规则（SPEC §2、Schema $defs.action）。</summary>
public static partial class ActionNames
{
    [GeneratedRegex("^(PING|PONG|DISCOVER|FILE_TRANSFER|EXEC_COMMAND|[a-z][a-z0-9]*(\\.[a-zA-Z][a-zA-Z0-9_]*)+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public const string Ping = "PING";
    public const string Pong = "PONG";
    public const string Discover = "DISCOVER";
    public const string FileTransfer = "FILE_TRANSFER";
    public const string ExecCommand = "EXEC_COMMAND";
    public const string StatusChanged = "status.changed";
    public const string AuditExecuted = "audit.action.executed";
    public const string AuthChallenge = "auth.challenge";
    public const string AuthVerify = "auth.verify";
    public const string FileOffer = "file.offer";
    public const string FileAccept = "file.accept";
    public const string FileCommit = "file.commit";
    public const string FileAbort = "file.abort";

    public static bool IsValid(string? action) => action is not null && Pattern().IsMatch(action);
}
