using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.Common;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;

namespace TacticalRmmMcp.Modules.TacticalRmm.Services;

internal sealed record TacticalRmmRawResponse(int Status, byte[] Body, string? ContentType);

/// <summary>
/// Tactical RMM REST client bound to one session's credential (a knox token or an API key).
/// </summary>
public class TacticalRmmClient {
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(McpToolLimits.TacticalRmmRequestTimeoutSeconds);

    private readonly TacticalRmmSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly string _credential;
    private readonly string? _sessionId;
    private readonly ILogger<TacticalRmmClient>? _logger;
    private readonly TacticalRmmReadCache? _readCache;
    private readonly Func<CancellationToken, Task>? _onUsed;
    private readonly Func<Task>? _onRejected;

    internal TacticalRmmClient(
        TacticalRmmSettings settings,
        HttpClient httpClient,
        string credential,
        string? sessionId = null,
        ILogger<TacticalRmmClient>? logger = null,
        TacticalRmmReadCache? readCache = null,
        Func<CancellationToken, Task>? onUsed = null,
        Func<Task>? onRejected = null) {
        _settings = settings;
        _httpClient = httpClient;
        _credential = credential;
        _sessionId = sessionId;
        _logger = logger;
        _readCache = readCache;
        _onUsed = onUsed;
        _onRejected = onRejected;
    }

    private string CacheTenant => TacticalRmmReadCache.TenantKey(_settings);

    internal string? SessionId => _sessionId;

    internal bool UsesApiKey => TacticalRmmCredential.IsApiKey(_credential);

    internal Task<T> GetCachedAsync<T>(
        TacticalRmmCacheTier tier, string endpoint, Dictionary<string, string>? queryParams,
        IReadOnlyCollection<string>? tags, CancellationToken cancellationToken) =>
        CachedAsync(tier, "GET " + endpoint, TacticalRmmReadCache.CanonicalQuery(queryParams), tags,
            ct => GetAsync<T>(endpoint, queryParams, ct), cancellationToken);

    internal Task<T> CachedAsync<T>(
        TacticalRmmCacheTier tier, string operation, string keyMaterial, IReadOnlyCollection<string>? tags,
        Func<CancellationToken, Task<T>> fetch, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(fetch);
        return _readCache is null
            ? fetch(cancellationToken)
            : _readCache.GetOrFetchAsync(CacheTenant, _sessionId, tier, operation, keyMaterial, tags ?? [], fetch, cancellationToken);
    }

    internal Task InvalidateCacheAsync(IEnumerable<string> tags, CancellationToken cancellationToken) =>
        _readCache?.InvalidateAsync(CacheTenant, tags, cancellationToken) ?? Task.CompletedTask;

    internal Task InvalidateCacheAfterUntypedWriteAsync(CancellationToken cancellationToken) =>
        _readCache?.InvalidateAfterUntypedWriteAsync(CacheTenant, _sessionId, cancellationToken) ?? Task.CompletedTask;

    internal Task<bool> ClearSessionCacheAsync(CancellationToken cancellationToken) =>
        _readCache?.ClearSessionAsync(CacheTenant, _sessionId, cancellationToken) ?? Task.FromResult(false);

    public async Task<T> GetAsync<T>(string endpoint, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var bytes = await SendAsync(HttpMethod.Get, endpoint, queryParams, null, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(bytes);
    }

    public async Task<T> PostAsync<T>(
        string endpoint, object? body, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var bytes = await SendAsync(HttpMethod.Post, endpoint, queryParams, body ?? new { }, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(bytes);
    }

    public async Task<T> PutAsync<T>(
        string endpoint, object? body, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var bytes = await SendAsync(HttpMethod.Put, endpoint, queryParams, body ?? new { }, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(bytes);
    }

    public async Task<T> PatchAsync<T>(
        string endpoint, object? body, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var bytes = await SendAsync(HttpMethod.Patch, endpoint, queryParams, body ?? new { }, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(bytes);
    }

    public async Task<T> DeleteAsync<T>(
        string endpoint, object? body = null, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var bytes = await SendAsync(HttpMethod.Delete, endpoint, queryParams, body, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(bytes);
    }

    /// <summary>Sends a request and returns the status and body without throwing on 4xx/5xx (401 still ends the session).</summary>
    internal async Task<TacticalRmmRawResponse> SendRawAsync(
        HttpMethod method, string endpoint, Dictionary<string, string>? queryParams, object? body, CancellationToken cancellationToken) {
        using var request = BuildRequest(method, endpoint, queryParams, body, out var requestBytes);
        var sw = Stopwatch.StartNew();
        var (response, bytes) = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        using var _ = response;
        sw.Stop();
        await AfterResponseAsync(response.StatusCode, cancellationToken).ConfigureAwait(false);
        _logger?.TacticalRmmResponse(method.Method, LogValue.Path(endpoint), (int)response.StatusCode, requestBytes, bytes.Length, sw.ElapsedMilliseconds);
        return new TacticalRmmRawResponse((int)response.StatusCode, bytes, response.Content.Headers.ContentType?.MediaType);
    }

    private async Task<byte[]> SendAsync(
        HttpMethod method, string endpoint, Dictionary<string, string>? queryParams, object? body, CancellationToken cancellationToken) {
        using var request = BuildRequest(method, endpoint, queryParams, body, out var requestBytes);
        if (body is null) {
            _logger?.TacticalRmmRequest(method.Method, LogValue.Path(endpoint));
        } else {
            _logger?.TacticalRmmRequestWithBody(method.Method, LogValue.Path(endpoint), requestBytes);
        }

        var sw = Stopwatch.StartNew();
        var (response, bytes) = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        using var _ = response;
        sw.Stop();
        await AfterResponseAsync(response.StatusCode, cancellationToken).ConfigureAwait(false);

        var operation = $"{method.Method} {LogValue.Path(endpoint)}";
        if (!response.IsSuccessStatusCode) {
            TacticalRmmResponseSanitizer.LogFailure(
                _logger, operation, response.StatusCode, bytes.Length, sw.ElapsedMilliseconds, () => Encoding.UTF8.GetString(bytes));
            throw TacticalRmmResponseSanitizer.ApiException(operation, response.StatusCode, Encoding.UTF8.GetString(bytes));
        }
        _logger?.TacticalRmmResponse(method.Method, LogValue.Path(endpoint), (int)response.StatusCode, requestBytes, bytes.Length, sw.ElapsedMilliseconds);
        return bytes;
    }

    /// <summary>How long one request may wait for Tactical RMM; raise it for calls that wait on an agent.</summary>
    internal TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

    private async Task<(HttpResponseMessage Response, byte[] Bytes)> ExchangeAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        HttpResponseMessage? response = null;
        try {
            response = await _httpClient.SendAsync(request, deadline.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            return (response, bytes);
        } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
            response?.Dispose();
            throw new TaskCanceledException(ex.Message, new TimeoutException(McpToolLimits.RequestTimeoutMessage(RequestTimeout)));
        } catch {
            response?.Dispose();
            throw;
        }
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method, string endpoint, Dictionary<string, string>? queryParams, object? body, out int requestBytes) {
        var request = new HttpRequestMessage(method, BuildUrl(endpoint, queryParams));
        TacticalRmmCredential.Apply(request, _credential);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        requestBytes = 0;
        if (body is not null) {
            var json = body is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(body);
            requestBytes = Encoding.UTF8.GetByteCount(json);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return request;
    }

    private async Task AfterResponseAsync(HttpStatusCode status, CancellationToken cancellationToken) {
        if (status == HttpStatusCode.Unauthorized) {
            if (_onRejected is not null) {
                await _onRejected().ConfigureAwait(false);
            }
            throw new UnauthorizedAccessException(
                UsesApiKey ? "Tactical RMM rejected the API key." : "Tactical RMM ended this sign-in session.");
        }
        if ((int)status < 500 && _onUsed is not null) {
            await _onUsed(cancellationToken).ConfigureAwait(false);
        }
    }

    internal string BuildUrl(string endpoint, Dictionary<string, string>? queryParams) {
        var path = endpoint.StartsWith('/') ? endpoint : "/" + endpoint;
        var url = _settings.Url.TrimEnd('/') + path;
        if (queryParams is null || queryParams.Count == 0) {
            return url;
        }
        var query = string.Join("&", queryParams.Select(kvp =>
            $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + query;
    }

    private static T Deserialize<T>(byte[] bytes) {
        if (bytes.Length == 0) {
            return JsonSerializer.Deserialize<T>("null")!;
        }
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidOperationException("Invalid API response");
    }
}
