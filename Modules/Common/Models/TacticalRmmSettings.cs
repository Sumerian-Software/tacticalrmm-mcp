namespace TacticalRmmMcp.Modules.Common.Models;

internal static class TacticalRmmAuthMethods {
    internal const string Sso = "sso";
    internal const string Local = "local";
    internal static readonly string[] All = [Sso, Local];
}

internal class TacticalRmmSettings {
    /// <summary>Tactical RMM API base URL (the backend host, e.g. https://api.example.com).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Interactive sign-in methods offered on the sign-in page: sso and/or local.</summary>
    public IReadOnlyList<string> AuthMethods { get; set; } = [TacticalRmmAuthMethods.Sso, TacticalRmmAuthMethods.Local];

    /// <summary>SSO provider id to use without showing a chooser; null lists the providers Tactical RMM reports.</summary>
    public string? SsoProvider { get; set; }

    /// <summary>
    /// Base URL where browsers reach this server's /sso routes. Must be a host in Tactical RMM's
    /// ALLOWED_HOSTS that also receives cookies for <see cref="SsoCookieDomain"/>.
    /// </summary>
    public string SsoBaseUrl { get; set; } = string.Empty;

    /// <summary>Domain attribute Tactical RMM puts on its session cookie (SESSION_COOKIE_DOMAIN, its root domain).</summary>
    public string SsoCookieDomain { get; set; } = string.Empty;

    public string SessionCookieName { get; set; } = "sessionid";
    public string CsrfCookieName { get; set; } = "csrftoken";

    /// <summary>Tactical RMM API key used for every call instead of a per-user sign-in (stdio or service use).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Tactical RMM's REST_KNOX TOKEN_TTL; knox extends a token by this much on use.</summary>
    public TimeSpan KnoxTokenTtl { get; set; } = TimeSpan.FromHours(5);

    /// <summary>file (default) or redis.</summary>
    public string TokenStoreBackend { get; set; } = "file";
    public string TokenStorePath { get; set; } = string.Empty;
    /// <summary>StackExchange.Redis connection string when <see cref="TokenStoreBackend"/> is redis.</summary>
    public string? RedisConnection { get; set; }

    public bool SsoEnabled => AuthMethods.Contains(TacticalRmmAuthMethods.Sso, StringComparer.Ordinal);
    public bool LocalEnabled => AuthMethods.Contains(TacticalRmmAuthMethods.Local, StringComparer.Ordinal);
    public bool UsesApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    public string ApiOrigin {
        get {
            var uri = new Uri(Url);
            return uri.GetLeftPart(UriPartial.Authority);
        }
    }

    /// <summary>
    /// Tactical RMM derives its cookie domain from the API host with tldextract; dropping the first label
    /// matches it for ordinary hosts. Multi-label public suffixes (example.co.uk) need TRMM_SSO_COOKIE_DOMAIN.
    /// </summary>
    internal static string DefaultCookieDomain(string apiUrl) {
        var host = new Uri(apiUrl).Host;
        var labels = host.Split('.');
        return labels.Length <= 2 ? host : string.Join('.', labels[^2..]);
    }
}
