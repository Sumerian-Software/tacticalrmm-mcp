using TacticalRmmMcp.Modules.Authentication.Services;

namespace TacticalRmmMcp.Modules.Authentication.Models;

/// <summary>
/// Tracks a pending sign-in: the MCP client's redirect and PKCE details, plus the Tactical RMM
/// CSRF token once an SSO redirect has started.
/// </summary>
internal class PendingAuth : IExpiring {
    public required string ClientRedirectUri { get; init; }
    public string? ClientState { get; init; }
    public required string ClientCodeChallenge { get; init; }
    public required string ClientCode { get; init; }
    public required long Expires { get; init; }
    public bool IsDirectLogin { get; init; }
    /// <summary>OAuth client_id of the requesting MCP client (DCR-issued).</summary>
    public string? ClientId { get; init; }
    /// <summary>RFC 8707 resource indicator bound at authorize time.</summary>
    public string? Resource { get; init; }
    public string? UpstreamCsrfToken { get; init; }
    public int FailedAttempts { get; init; }
    /// <summary>The Tactical RMM sign-in SSO produced, held until the user confirms on the consent page.</summary>
    public string? SsoCredential { get; init; }
    public long SsoExpiresAt { get; init; }
    public string? SsoPrincipal { get; init; }
    /// <summary>SHA-256 of the nonce in the consent cookie, so only the browser that finished SSO can confirm.</summary>
    public string? ConsentNonceHash { get; init; }
}
