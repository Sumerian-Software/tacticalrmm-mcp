using System.Security.Cryptography;
using System.Text;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Authentication.Services;

/// <summary>
/// Opt-in OAuth 2.1 <c>client_credentials</c> grant configuration for headless external skill runners.
/// When enabled, external callers authenticate to <c>/token</c> with a dedicated MCP service client ID
/// and secret and receive a short-lived opaque <c>mcp_...</c> session token backed by a Tactical RMM
/// API key (Settings &gt; Global Settings &gt; API Keys) that remains server-side.
/// </summary>
internal sealed record ClientCredentialsOptions {
    internal const string EnabledEnv = "MCP_CLIENT_CREDENTIALS_ENABLED";
    internal const string ServiceClientIdEnv = "MCP_SERVICE_CLIENT_ID";
    internal const string ServiceClientSecretEnv = "MCP_SERVICE_CLIENT_SECRET";
    internal const string ServiceApiKeyEnv = "TRMM_SERVICE_API_KEY";

    internal static readonly ClientCredentialsOptions Disabled = new();

    public bool Enabled { get; init; }
    public string ServiceClientId { get; init; } = "";
    public string ServiceClientSecret { get; init; } = "";
    public string TacticalRmmApiKey { get; init; } = "";

    internal static bool IsConfigured =>
        McpRuntime.HostMode == McpHostMode.Http && IsEnabledFlag(AppSettings.Get(EnabledEnv));

    internal static ClientCredentialsOptions FromConfiguration(IConfiguration configuration, McpHostMode? hostMode = null) {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = hostMode ?? McpRuntime.HostMode;
        if (mode != McpHostMode.Http || !IsEnabledFlag(configuration[EnabledEnv])) {
            return Disabled;
        }

        var problems = new List<string>();
        var serviceClientId = ReadValue(configuration[ServiceClientIdEnv]);
        if (string.IsNullOrEmpty(serviceClientId)) {
            problems.Add($"{ServiceClientIdEnv} is required");
        }

        var serviceClientSecret = ReadSecret(configuration, ServiceClientSecretEnv);
        if (string.IsNullOrEmpty(serviceClientSecret)) {
            problems.Add($"{ServiceClientSecretEnv} (or {ServiceClientSecretEnv}_FILE) is required");
        }

        var apiKey = ReadSecret(configuration, ServiceApiKeyEnv);
        if (string.IsNullOrEmpty(apiKey)) {
            problems.Add($"{ServiceApiKeyEnv} (or {ServiceApiKeyEnv}_FILE) is required");
        }

        if (problems.Count > 0) {
            throw new InvalidOperationException(
                $"OAuth client_credentials grant is on ({EnabledEnv}=true) but its configuration is invalid:\n- " +
                string.Join("\n- ", problems));
        }

        return new ClientCredentialsOptions {
            Enabled = true,
            ServiceClientId = serviceClientId!,
            ServiceClientSecret = serviceClientSecret!,
            TacticalRmmApiKey = apiKey!
        };
    }

    internal bool VerifyClient(string? clientId, string? clientSecret) {
        if (!Enabled || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret)) {
            return false;
        }
        // Evaluate both comparisons without short-circuiting to avoid leaking which field matched.
        var idMatch = FixedTimeEquals(clientId, ServiceClientId);
        var secretMatch = FixedTimeEquals(clientSecret, ServiceClientSecret);
        return idMatch & secretMatch;
    }

    public override string ToString() => nameof(ClientCredentialsOptions);

    private static bool IsEnabledFlag(string? value) =>
        HttpStartupGuards.IsTruthy(value?.Trim().ToLowerInvariant());

    private static string? ReadValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadSecret(IConfiguration configuration, string name) =>
        ReadValue(SecretEnv.Get(name)) ?? ReadValue(configuration[name]);

    private static bool FixedTimeEquals(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
