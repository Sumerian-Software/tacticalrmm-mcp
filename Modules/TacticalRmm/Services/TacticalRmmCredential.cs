using System.Net.Http.Headers;

namespace TacticalRmmMcp.Modules.TacticalRmm.Services;

/// <summary>
/// The upstream credential a session holds: a knox token from an SSO or local sign-in, or an API key.
/// Stored as one tagged string so the token stores keep a single access-token field.
/// </summary>
internal static class TacticalRmmCredential {
    private const string KnoxPrefix = "knox:";
    private const string ApiKeyPrefix = "apikey:";

    internal static string Knox(string token) => KnoxPrefix + token;

    internal static string ApiKey(string key) => ApiKeyPrefix + key;

    internal static bool IsApiKey(string credential) => credential.StartsWith(ApiKeyPrefix, StringComparison.Ordinal);

    internal static string Secret(string credential) =>
        credential.StartsWith(KnoxPrefix, StringComparison.Ordinal) ? credential[KnoxPrefix.Length..]
        : IsApiKey(credential) ? credential[ApiKeyPrefix.Length..]
        : credential;

    internal static void Apply(HttpRequestMessage request, string credential) {
        ArgumentNullException.ThrowIfNull(request);
        if (IsApiKey(credential)) {
            request.Headers.Add("X-API-KEY", Secret(credential));
        } else {
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", Secret(credential));
        }
    }
}
