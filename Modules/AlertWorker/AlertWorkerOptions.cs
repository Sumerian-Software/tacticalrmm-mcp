using System.Globalization;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;

namespace TacticalRmmMcp.Modules.AlertWorker;

internal enum AlertModelProvider {
    OpenAi,
    Anthropic
}

/// <summary>
/// The alert worker: on alerts matching an operator's rules, a model investigates read-only through this server's own MCP
/// tools and may propose a write for a person to approve. Off unless TRMM_ALERT_WORKER_RULES_FILE is set.
/// </summary>
internal sealed record AlertWorkerOptions {
    internal const string RulesFileEnv = "TRMM_ALERT_WORKER_RULES_FILE";
    internal const string ProviderEnv = "TRMM_ALERT_WORKER_PROVIDER";
    internal const string BaseUrlEnv = "TRMM_ALERT_WORKER_BASE_URL";
    internal const string ModelEnv = "TRMM_ALERT_WORKER_MODEL";
    internal const string ApiKeyEnv = "TRMM_ALERT_WORKER_API_KEY";
    internal const string ApiKeyHeaderEnv = "TRMM_ALERT_WORKER_API_KEY_HEADER";
    internal const string TacticalRmmApiKeyEnv = "TRMM_ALERT_WORKER_TRMM_API_KEY";
    internal const string MaxRunsPerDayEnv = "TRMM_ALERT_WORKER_MAX_RUNS_PER_DAY";
    internal const string MaxTokensEnv = "TRMM_ALERT_WORKER_MAX_TOKENS";
    internal const string TimeoutSecondsEnv = "TRMM_ALERT_WORKER_TIMEOUT_SECONDS";
    internal const string McpUrlEnv = "TRMM_ALERT_WORKER_MCP_URL";
    internal const string ClientId = "tacticalrmm-mcp-alert-worker";
    internal const int MaxTurns = 12;
    internal const int MaxOutputTokensPerCall = 4096;

    public bool Enabled { get; init; }
    public IReadOnlyList<AlertWorkerRule> Rules { get; init; } = [];
    public AlertModelProvider Provider { get; init; }
    public Uri BaseUrl { get; init; } = new("https://api.openai.com/v1");
    public string Model { get; init; } = "";
    public string? ApiKey { get; init; }
    public string? ApiKeyHeader { get; init; }
    public string TacticalRmmApiKey { get; init; } = "";
    public int MaxRunsPerDay { get; init; } = 50;
    public int MaxTokensPerRun { get; init; } = 60_000;
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromSeconds(180);
    public Uri? McpUrl { get; init; }

    public static AlertWorkerOptions Disabled { get; } = new();

    internal static AlertWorkerOptions FromConfiguration(IConfiguration configuration, McpHostMode hostMode, int httpPort, McpToolsets toolsets) {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(toolsets);
        var file = configuration[RulesFileEnv];
        if (string.IsNullOrWhiteSpace(file)) {
            return Disabled;
        }
        var problems = new List<string>();
        if (hostMode != McpHostMode.Http) {
            problems.Add("the alert worker runs only in HTTP mode (--http)");
        }
        if (!toolsets.EnabledToolsets.Contains(McpToolsets.Proposals)) {
            problems.Add($"the alert worker files proposals: add proposals to {McpToolsets.ToolsetsEnv}");
        }
        var provider = configuration[ProviderEnv]?.Trim().ToLowerInvariant() switch {
            "openai" => AlertModelProvider.OpenAi,
            "anthropic" => AlertModelProvider.Anthropic,
            var other => Problem(problems, $"{ProviderEnv} must be openai (any OpenAI-compatible API) or anthropic, not '{other}'", AlertModelProvider.OpenAi)
        };
        var baseUrl = configuration[BaseUrlEnv] is { Length: > 0 } rawUrl
            ? Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed) && parsed.Scheme is "https" or "http"
                ? parsed
                : Problem<Uri?>(problems, $"{BaseUrlEnv} must be an absolute http(s) URL", null)
            : new Uri(provider == AlertModelProvider.Anthropic ? "https://api.anthropic.com" : "https://api.openai.com/v1");
        var model = configuration[ModelEnv]?.Trim();
        if (string.IsNullOrEmpty(model)) {
            problems.Add($"{ModelEnv} is required (the provider's model name)");
        }
        var tacticalRmmKey = SecretEnv.Get(TacticalRmmApiKeyEnv);
        if (string.IsNullOrWhiteSpace(tacticalRmmKey)) {
            problems.Add($"{TacticalRmmApiKeyEnv} (or _FILE) is required: the Tactical RMM API key whose user the worker reads and proposes as");
        }
        var mcpUrl = configuration[McpUrlEnv] is { Length: > 0 } rawMcp
            ? Uri.TryCreate(rawMcp.Trim(), UriKind.Absolute, out var m) ? m : Problem<Uri?>(problems, $"{McpUrlEnv} must be an absolute URL", null)
            : new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{httpPort}/mcp"));

        var rules = new List<AlertWorkerRule>();
        try {
            var (parsedRules, errors) = AlertWorkerRules.Parse(File.ReadAllText(file.Trim()));
            rules = parsedRules;
            problems.AddRange(errors.Select(e => $"{RulesFileEnv}: {e}"));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            problems.Add($"{RulesFileEnv}: can't read '{file}': {ex.Message}");
        }
        var options = new AlertWorkerOptions {
            Enabled = true,
            Rules = rules,
            Provider = provider,
            BaseUrl = baseUrl ?? new Uri("https://invalid"),
            Model = model ?? "",
            ApiKey = SecretEnv.Get(ApiKeyEnv),
            ApiKeyHeader = configuration[ApiKeyHeaderEnv] is { Length: > 0 } header ? header.Trim() : null,
            TacticalRmmApiKey = tacticalRmmKey ?? "",
            MaxRunsPerDay = ReadInt(configuration, MaxRunsPerDayEnv, 50, 1, 10_000, problems),
            MaxTokensPerRun = ReadInt(configuration, MaxTokensEnv, 60_000, 1_000, 2_000_000, problems),
            RunTimeout = TimeSpan.FromSeconds(ReadInt(configuration, TimeoutSecondsEnv, 180, 10, 900, problems)),
            McpUrl = mcpUrl
        };
        return problems.Count == 0
            ? options
            : throw new InvalidOperationException("The alert worker configuration is invalid:\n- " + string.Join("\n- ", problems));
    }

    private static T Problem<T>(List<string> problems, string message, T fallback) {
        problems.Add(message);
        return fallback;
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max, List<string> problems) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max) {
            return value;
        }
        problems.Add(string.Create(CultureInfo.InvariantCulture, $"{name} must be an integer from {min} to {max}"));
        return fallback;
    }
}
