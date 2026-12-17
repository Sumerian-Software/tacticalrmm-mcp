using System.Globalization;
using TacticalRmmMcp.Modules.Common.Security;

namespace TacticalRmmMcp.Modules.Common.Models;

/// <summary>
/// Application configuration loaded from environment variables
/// </summary>
internal class AppConfig {
    public TacticalRmmSettings TacticalRmm { get; set; } = new();
    public required string AuthBaseUrl { get; init; }
    /// <summary>
    /// Public base URL used for login links and other user-facing URLs.
    /// Defaults to AuthBaseUrl. Set TRMM_PUBLIC_URL (or PUBLIC_BASE_URL) to
    /// override when the externally reachable URL differs from the OAuth redirect base.
    /// </summary>
    public string PublicBaseUrl { get; init; } = "";
    public int HttpPort { get; init; }

    public static AppConfig LoadFromEnvironment() {
        var config = new ConfigurationBuilder()
            .AddUserSecrets(typeof(AppConfig).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();
        return LoadFromConfiguration(config);
    }

    public static AppConfig LoadFromConfiguration(IConfiguration config) {
        ArgumentNullException.ThrowIfNull(config);

        var tacticalRmmUrl = (config["TRMM_URL"]
            ?? throw new InvalidOperationException("TRMM_URL environment variable is required (the Tactical RMM API URL, e.g. https://api.example.com)"))
            .TrimEnd('/');
        if (!Uri.TryCreate(tacticalRmmUrl, UriKind.Absolute, out var apiUri) || (apiUri.Scheme != "https" && apiUri.Scheme != "http")) {
            throw new InvalidOperationException("TRMM_URL must be an absolute http(s) URL");
        }
        var tokenStoreBackend = config["TRMM_TOKEN_STORE_BACKEND"] ?? "file";
        var tokenStorePath = config["TRMM_TOKEN_STORE"] ?? "./data/tokens.json";
        var redisConnection = SecretEnv.Get("TRMM_REDIS_CONNECTION");
        var authBaseUrl = config["AUTH_BASE_URL"] ?? "";
        var publicBaseUrl = config["TRMM_PUBLIC_URL"]
            ?? config["PUBLIC_BASE_URL"]
            ?? authBaseUrl;
        var httpPort = int.Parse(config["HTTP_PORT"] ?? "3000", CultureInfo.InvariantCulture);

        if (string.IsNullOrEmpty(authBaseUrl)) {
            authBaseUrl = $"http://localhost:{httpPort}";
        }
        if (string.IsNullOrEmpty(publicBaseUrl)) {
            publicBaseUrl = authBaseUrl;
        }

        var ssoBaseUrl = (config["TRMM_SSO_BASE_URL"] is { Length: > 0 } sso ? sso : publicBaseUrl.TrimEnd('/') + "/sso").TrimEnd('/');
        var knoxHours = double.TryParse(config["TRMM_KNOX_TTL_HOURS"], NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && hours > 0
            ? hours
            : 5;

        return new AppConfig {
            TacticalRmm = new TacticalRmmSettings {
                Url = tacticalRmmUrl,
                AuthMethods = ParseAuthMethods(config["TRMM_AUTH_METHODS"]),
                SsoProvider = string.IsNullOrWhiteSpace(config["TRMM_SSO_PROVIDER"]) ? null : config["TRMM_SSO_PROVIDER"]!.Trim(),
                SsoBaseUrl = ssoBaseUrl,
                SsoCookieDomain = config["TRMM_SSO_COOKIE_DOMAIN"] is { Length: > 0 } domain
                    ? domain.Trim().TrimStart('.')
                    : TacticalRmmSettings.DefaultCookieDomain(tacticalRmmUrl),
                SessionCookieName = config["TRMM_SESSION_COOKIE_NAME"] is { Length: > 0 } sessionCookie ? sessionCookie : "sessionid",
                CsrfCookieName = config["TRMM_CSRF_COOKIE_NAME"] is { Length: > 0 } csrfCookie ? csrfCookie : "csrftoken",
                ApiKey = SecretEnv.Get("TRMM_API_KEY"),
                KnoxTokenTtl = TimeSpan.FromHours(knoxHours),
                TokenStoreBackend = tokenStoreBackend,
                TokenStorePath = tokenStorePath,
                RedisConnection = redisConnection
            },
            AuthBaseUrl = authBaseUrl,
            PublicBaseUrl = publicBaseUrl,
            HttpPort = httpPort
        };
    }

    internal static IReadOnlyList<string> ParseAuthMethods(string? raw) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0) {
            return TacticalRmmAuthMethods.All;
        }
        foreach (var name in names.Where(n => !TacticalRmmAuthMethods.All.Contains(n, StringComparer.Ordinal))) {
            throw new InvalidOperationException(
                $"Unknown sign-in method '{name}' in TRMM_AUTH_METHODS. Methods: {string.Join(", ", TacticalRmmAuthMethods.All)}.");
        }
        return names;
    }
}
