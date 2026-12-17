using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;

namespace TacticalRmmMcp.Modules.TacticalRmm.Services;

/// <summary>
/// Creates a <see cref="TacticalRmmClient"/> for the caller: the MCP session's credential in HTTP mode,
/// the default session in stdio mode, or TRMM_API_KEY in stdio mode when no one has signed in.
/// </summary>
public class TacticalRmmClientFactory {
    internal const string HttpClientName = "tacticalrmm";

    private static readonly TimeSpan SlideInterval = TimeSpan.FromMinutes(10);

    private readonly TacticalRmmSettings _settings;
    private readonly McpAuthenticationService _authService;
    private readonly ITokenStore _tokenStorage;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TacticalRmmReadCache? _readCache;
    private readonly TimeProvider _time;

    internal TacticalRmmClientFactory(
        TacticalRmmSettings settings,
        McpAuthenticationService authService,
        ITokenStore tokenStorage,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        TacticalRmmReadCache? readCache = null,
        TimeProvider? time = null) {
        _settings = settings;
        _authService = authService;
        _tokenStorage = tokenStorage;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _readCache = readCache;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Returns null when no authenticated session is available.</summary>
    public async Task<TacticalRmmClient?> CreateClientAsync(HttpContext? context, CancellationToken cancellationToken = default) {
        string? credential = null;
        string? sessionId = null;
        long? expiresAt = null;

        if (context != null) {
            credential = _authService.GetTokenFromContext(context);
            sessionId = _authService.GetSessionIdFromContext(context);
            expiresAt = _authService.GetTokenExpiryFromContext(context);

            if (string.IsNullOrEmpty(credential)) {
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
                    var entry = await _tokenStorage.GetTokenAsync(authHeader[7..], cancellationToken).ConfigureAwait(false);
                    if (entry != null) {
                        sessionId = entry.SessionId;
                        credential = entry.AccessToken;
                        expiresAt = entry.ExpiresAt;
                    }
                }
            }
        } else {
            var defaultSession = await _tokenStorage.GetDefaultTokenAsync(cancellationToken).ConfigureAwait(false);
            if (defaultSession is not null && SessionValidity.IsUsable(defaultSession)) {
                sessionId = defaultSession.SessionId;
                credential = defaultSession.AccessToken;
                expiresAt = defaultSession.ExpiresAt;
            } else if (_settings.UsesApiKey) {
                credential = TacticalRmmCredential.ApiKey(_settings.ApiKey!);
            }
        }

        if (string.IsNullOrEmpty(credential)) {
            return null;
        }

        return new TacticalRmmClient(
            _settings,
            _httpClientFactory.CreateClient(HttpClientName),
            credential,
            sessionId,
            _loggerFactory.CreateLogger<TacticalRmmClient>(),
            _readCache,
            onUsed: sessionId is null || TacticalRmmCredential.IsApiKey(credential) ? null : SlideExpiry(sessionId, credential, expiresAt, context),
            onRejected: sessionId is null ? null : () => _tokenStorage.InvalidateSessionAsync(sessionId));
    }

    /// <summary>Throws <see cref="UnauthorizedAccessException"/> when no authenticated session is available.</summary>
    public async Task<TacticalRmmClient> CreateClientOrThrowAsync(HttpContext? context, CancellationToken cancellationToken = default) =>
        await CreateClientAsync(context, cancellationToken).ConfigureAwait(false)
        ?? throw new UnauthorizedAccessException("No authenticated Tactical RMM session");

    // Knox (AUTO_REFRESH) pushes a token's expiry out by TOKEN_TTL on use, at most every MIN_REFRESH_INTERVAL; mirror that locally.
    private Func<CancellationToken, Task> SlideExpiry(string sessionId, string credential, long? expiresAt, HttpContext? context) {
        var slid = false;
        return async _ => {
            if (slid) {
                return;
            }
            slid = true;
            var now = _time.GetUtcNow();
            var next = now.Add(_settings.KnoxTokenTtl).ToUnixTimeMilliseconds();
            if (expiresAt is { } current && next - current < SlideInterval.TotalMilliseconds) {
                return;
            }
            await _tokenStorage.UpdateSessionTokensAsync(sessionId, credential, string.Empty, next).ConfigureAwait(false);
            if (context is not null) {
                _authService.StoreTokenInContext(context, credential, string.Empty, next);
            }
        };
    }
}
