using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Mcp;

internal static class DesktopSetupEvaluator {
    internal sealed record SetupCheck(string Id, bool Ok, string Detail);

    internal sealed record SetupStatus(
        string Mode,
        bool ReadyForTools,
        bool Authenticated,
        string LoginUrl,
        string? NextStep,
        IReadOnlyList<SetupCheck> Checks,
        string DesktopSetupHint);

    internal static SetupStatus Evaluate(AppConfig config, bool authenticated) {
        var loginUrl = TacticalRmmMcpConstants.GetLoginUrl(config);
        var checks = new List<SetupCheck> {
            new("trmm_url", !string.IsNullOrWhiteSpace(config.TacticalRmm.Url),
                string.IsNullOrWhiteSpace(config.TacticalRmm.Url) ? "TRMM_URL is not set" : config.TacticalRmm.Url),
            new("sign_in", config.TacticalRmm.LocalEnabled || config.TacticalRmm.UsesApiKey,
                config.TacticalRmm.UsesApiKey ? "TRMM_API_KEY is set"
                : config.TacticalRmm.LocalEnabled ? "local Tactical RMM sign-in (username, password, TOTP)"
                : "SSO can't reach a desktop server: add local to TRMM_AUTH_METHODS or set TRMM_API_KEY"),
            new("token_store", Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(config.TacticalRmm.TokenStorePath)) ?? "./data"),
                $"sessions stored at {config.TacticalRmm.TokenStorePath}"),
            new("oauth_listener", !AppConfigRuntime.PortFallbackActive,
                AppConfigRuntime.PortFallbackActive
                    ? $"Port {config.HttpPort} was busy — using {AppConfigRuntime.EffectivePublicBaseUrl}. Set AUTH_BASE_URL to match or free the port and restart."
                    : $"OAuth server on {AppConfigRuntime.ResolveAuthBaseUrl(config)}"),
            new("session", authenticated || config.TacticalRmm.UsesApiKey,
                authenticated ? "active Tactical RMM session found"
                : config.TacticalRmm.UsesApiKey ? "no session — using TRMM_API_KEY"
                : "no session — browser login required")
        };

        string? nextStep = authenticated || config.TacticalRmm.UsesApiKey
            ? null
            : $"Ask the user to open {loginUrl} in a browser, sign in to Tactical RMM, then retry.";

        var desktopHint =
            "Desktop stdio: set TRMM_* settings with dotnet user-secrets (not the MCP host config env block when using WSL). "
            + "Restart the MCP host after changing them or the MCP binary.";

        return new SetupStatus(
            Mode: "desktop_stdio",
            ReadyForTools: checks.Where(c => c.Id is "trmm_url" or "sign_in").All(c => c.Ok),
            Authenticated: authenticated || config.TacticalRmm.UsesApiKey,
            LoginUrl: loginUrl,
            NextStep: nextStep,
            Checks: checks,
            DesktopSetupHint: desktopHint);
    }
}
