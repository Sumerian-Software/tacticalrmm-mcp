using TacticalRmmMcp.Modules.TacticalRmm.Catalog;

namespace TacticalRmmMcp.Modules.TacticalRmm.RawApi;

internal enum ApiPolicyAction {
    Allow,
    Confirm,
    Deny
}

internal sealed record ApiPolicyDecision(ApiPolicyAction Action, string Reason) {
    public string Summary => Action switch {
        ApiPolicyAction.Allow => "allowed",
        ApiPolicyAction.Confirm => "needs confirmation",
        _ => "denied: " + Reason
    };
}

internal static class ApiTiers {
    private static readonly Dictionary<string, ApiRiskTier> ByName = new(StringComparer.OrdinalIgnoreCase) {
        ["read"] = ApiRiskTier.Read,
        ["read-sensitive"] = ApiRiskTier.ReadSensitive,
        ["write"] = ApiRiskTier.Write,
        ["side-effect"] = ApiRiskTier.SideEffect,
        ["admin"] = ApiRiskTier.Admin,
        ["destructive"] = ApiRiskTier.Destructive,
        ["blocked"] = ApiRiskTier.Blocked
    };

    internal static string Names => string.Join(", ", ByName.Keys);

    internal static string Name(ApiRiskTier tier) => ByName.First(kv => kv.Value == tier).Key;

    internal static ApiRiskTier? Parse(string? name) =>
        name is not null && ByName.TryGetValue(name.Trim(), out var tier) ? tier : null;
}

/// <summary>
/// Decides whether a raw API operation runs, needs a confirmed second call, or is refused.
/// Deny patterns win, then read-only mode, then the allow list, then the tier rules.
/// </summary>
internal sealed class ApiPolicy(ApiPolicyOptions options, ApiCatalogService? catalogs = null) {
    public ApiPolicyOptions Options => options;

    /// <summary>
    /// Why the operator's settings refuse a typed tool's call, or null: deny and allow patterns (against the concrete path and
    /// its catalog route), read-only mode, and routes the catalog blocks.
    /// </summary>
    public string? OperatorDenial(string method, string path) {
        var concrete = path.TrimEnd('/');
        var op = catalogs?.Catalog?.Match(concrete + "/", method) is { Count: > 0 } matches ? matches[0].Operation : null;
        if (Matches(options.Deny, method, concrete, op?.Path)) {
            return $"matches {ApiPolicyOptions.DenyEnv}";
        }
        if (options.ReadOnly && (method != "GET" || ChangesSomething(op?.Tier))) {
            return $"the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true)";
        }
        if (options.Allow.Count > 0 && !Matches(options.Allow, method, concrete, op?.Path)) {
            return $"not in {ApiPolicyOptions.AllowEnv}";
        }
        return op?.Tier == ApiRiskTier.Blocked ? op.Note ?? "blocked" : null;
    }

    private static bool Matches(IReadOnlyList<string> patterns, string method, string concretePath, string? routePath) =>
        patterns.Any(p => ApiText.OpPatternMatch(p, method, concretePath) || (routePath is not null && ApiText.OpPatternMatch(p, method, routePath)));

    public ApiPolicyDecision Evaluate(ApiOperation op, ApiRiskTier tier, string? concretePath = null) {
        ArgumentNullException.ThrowIfNull(op);
        var concrete = concretePath?.TrimEnd('/') ?? op.Path;
        if (Matches(options.Deny, op.Method, concrete, op.Path)) {
            return Deny($"matches {ApiPolicyOptions.DenyEnv}");
        }
        if (options.ReadOnly && (op.Method != "GET" || ChangesSomething(tier))) {
            return Deny($"the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true)");
        }
        if (options.Allow.Count > 0 && !Matches(options.Allow, op.Method, concrete, op.Path)) {
            return Deny($"not in {ApiPolicyOptions.AllowEnv}");
        }
        return tier switch {
            ApiRiskTier.Blocked => options.Allow.Any(p => ApiPolicyOptions.NamesExplicitly(p) && ApiText.OpPatternMatch(p, op.Method, op.Path))
                ? Confirm($"blocked ({op.Note ?? "blocked"}), unlocked by {ApiPolicyOptions.AllowEnv}")
                : Deny(op.Note is { } note ? note.Replace("Blocked: ", "blocked: ", StringComparison.Ordinal) : "blocked"),
            ApiRiskTier.ReadSensitive when !options.AllowSensitiveReads =>
                Deny($"it can return secrets; the operator can set {ApiPolicyOptions.AllowSensitiveReadsEnv}=true"),
            ApiRiskTier.Admin when !options.AllowAdmin =>
                Deny($"admin operations are off; the operator can set {ApiPolicyOptions.AllowAdminEnv}=true"),
            ApiRiskTier.Destructive when !options.AllowDelete =>
                Deny($"deletes are off; the operator can set {ApiPolicyOptions.AllowDeleteEnv}=true"),
            _ when tier <= options.MaxTier =>
                new ApiPolicyDecision(ApiPolicyAction.Allow, $"{ApiTiers.Name(tier)} is within {ApiPolicyOptions.MaxTierEnv} ({ApiTiers.Name(options.MaxTier)})"),
            _ => Confirm($"{ApiTiers.Name(tier)} is above {ApiPolicyOptions.MaxTierEnv} ({ApiTiers.Name(options.MaxTier)})")
        };
    }

    private static bool ChangesSomething(ApiRiskTier? tier) => tier is > ApiRiskTier.ReadSensitive and < ApiRiskTier.Blocked;

    private static ApiPolicyDecision Deny(string reason) => new(ApiPolicyAction.Deny, reason);

    private static ApiPolicyDecision Confirm(string reason) => new(ApiPolicyAction.Confirm, reason);
}

internal sealed record ApiPolicyOptions {
    internal const string MaxTierEnv = "TRMM_API_MAX_TIER";
    internal const string ReadOnlyEnv = "TRMM_READ_ONLY";
    internal const string AllowAdminEnv = "TRMM_API_ALLOW_ADMIN";
    internal const string AllowDeleteEnv = "TRMM_API_ALLOW_DELETE";
    internal const string AllowEnv = "TRMM_API_ALLOW";
    internal const string DenyEnv = "TRMM_API_DENY";
    internal const string AllowSensitiveReadsEnv = "TRMM_API_ALLOW_SENSITIVE_READS";
    internal const string RequireHumanConfirmationEnv = "TRMM_REQUIRE_HUMAN_CONFIRMATION";

    private static readonly HashSet<string> PatternMethods = new(StringComparer.OrdinalIgnoreCase) { "*", "GET", "POST", "PUT", "PATCH", "DELETE" };

    /// <summary>Highest tier that runs without confirmation.</summary>
    public ApiRiskTier MaxTier { get; init; } = ApiRiskTier.Write;
    public bool ReadOnly { get; init; }
    public bool AllowAdmin { get; init; }
    public bool AllowDelete { get; init; }
    public IReadOnlyList<string> Allow { get; init; } = [];
    public IReadOnlyList<string> Deny { get; init; } = [];

    /// <summary>Lets the raw API read keystore values, server settings, MeshCentral session links and other secrets.</summary>
    public bool AllowSensitiveReads { get; init; }

    /// <summary>Refuses confirm-tier writes and actions when the MCP client can't ask the user (no elicitation).</summary>
    public bool RequireHumanConfirmation { get; init; }

    internal static ApiPolicyOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var maxTierText = configuration[MaxTierEnv];
        var maxTier = ApiRiskTier.Write;
        if (!string.IsNullOrWhiteSpace(maxTierText)) {
            maxTier = ApiTiers.Parse(maxTierText) is { } parsed && parsed != ApiRiskTier.Blocked
                ? parsed
                : throw new InvalidOperationException(
                    $"Unknown {MaxTierEnv} '{maxTierText.Trim()}'. Supported values: read, read-sensitive, write, side-effect, admin, destructive.");
        }
        return new ApiPolicyOptions {
            MaxTier = maxTier,
            ReadOnly = ReadBool(configuration, ReadOnlyEnv),
            AllowAdmin = ReadBool(configuration, AllowAdminEnv),
            AllowDelete = ReadBool(configuration, AllowDeleteEnv),
            Allow = ReadPatterns(configuration, AllowEnv),
            Deny = ReadPatterns(configuration, DenyEnv),
            AllowSensitiveReads = ReadBool(configuration, AllowSensitiveReadsEnv),
            RequireHumanConfirmation = ReadBool(configuration, RequireHumanConfirmationEnv)
        };
    }

    /// <summary>True when the pattern's first path segment has no wildcard, so it names specific resources.</summary>
    internal static bool NamesExplicitly(string pattern) {
        var path = PathPart(pattern);
        var first = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && !first.Contains('*', StringComparison.Ordinal);
    }

    private static string PathPart(string pattern) {
        var space = pattern.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? pattern : pattern[(space + 1)..];
    }

    private static bool ReadBool(IConfiguration configuration, string name) {
        var raw = configuration[name]?.Trim();
        if (string.IsNullOrEmpty(raw)) {
            return false;
        }
        return raw.ToLowerInvariant() switch {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new InvalidOperationException($"{name} must be true or false, not '{raw}'.")
        };
    }

    private static List<string> ReadPatterns(IConfiguration configuration, string name) =>
        [.. (configuration[name] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => NormalizePattern(name, p))];

    private static string NormalizePattern(string name, string pattern) {
        var space = pattern.IndexOf(' ', StringComparison.Ordinal);
        var method = space < 0 ? null : pattern[..space];
        var path = (space < 0 ? pattern : pattern[(space + 1)..]).Trim();
        if (method is not null && !PatternMethods.Contains(method)) {
            throw new InvalidOperationException($"{name}: '{pattern}' has an unknown method; use GET, POST, PUT, PATCH, DELETE or *.");
        }
        if (path.Length == 0 || !(path.StartsWith('/') || path.StartsWith('*')) || path.Contains(' ', StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                $"{name}: '{pattern}' isn't a path glob such as /agents*, /agents/* or POST /agents/*/cmd.");
        }
        if (path.Length > 1 && !path.EndsWith('*')) {
            path = path.TrimEnd('/');
        }
        return method is null ? path : method.ToUpperInvariant() + " " + path;
    }
}
