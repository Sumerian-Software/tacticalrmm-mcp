using System.Diagnostics;

namespace TacticalRmmMcp.Modules.TacticalRmm.Catalog;

/// <summary>
/// Builds the operation catalog from the OpenAPI spec bundled with this server (generated from the Tactical RMM
/// source with drf-spectacular), or from <c>TRMM_SPEC_FILE</c> for a spec generated against another Tactical RMM version.
/// Tactical RMM serves no schema unless SWAGGER_ENABLED is set, so nothing is fetched from the instance.
/// </summary>
internal sealed class ApiCatalogLoader {
    internal const string EmbeddedSpecName = "TacticalRmmMcp.schema.tacticalrmm-openapi.json";
    internal const long MaxSpecBytes = 64L * 1024 * 1024;

    private readonly ApiCatalogService _service;
    private readonly ApiCatalogOverlay _overlay;
    private readonly string _instanceUrl;
    private readonly ApiCatalogOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    internal ApiCatalogLoader(
        ApiCatalogService service,
        ApiCatalogOverlay overlay,
        string instanceUrl,
        ApiCatalogOptions options,
        ILogger<ApiCatalogLoader> logger,
        TimeProvider? timeProvider = null) {
        _service = service;
        _overlay = overlay;
        _instanceUrl = instanceUrl;
        _options = options;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    internal void Load() {
        var started = Stopwatch.GetTimestamp();
        try {
            var (spec, source) = ReadSpec();
            var data = new ApiCatalogBuilder(_overlay, _instanceUrl).Build(spec, _time.GetUtcNow());
            var catalog = new ApiCatalog(data, _overlay.CommonFields);
            _service.SetLoaded(catalog, source, null, data.BuiltAt, _time.GetUtcNow());
            _logger.LogInformation("API catalog loaded | source={Source} operations={Operations} elapsed={ElapsedMs}ms",
                source, catalog.Operations.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ApiCatalogLoadException) {
            _service.SetFailed(ex.Message);
            _logger.LogError("API catalog failed to load | error={Error}", ex.Message);
        }
    }

    private (byte[] Spec, string Source) ReadSpec() {
        if (_options.SpecFile is { } file) {
            var info = new FileInfo(file);
            if (!info.Exists) {
                throw new ApiCatalogLoadException($"TRMM_SPEC_FILE '{file}' does not exist.");
            }
            if (info.Length > MaxSpecBytes) {
                throw new ApiCatalogLoadException($"TRMM_SPEC_FILE is larger than {MaxSpecBytes} bytes.");
            }
            return (File.ReadAllBytes(file), "file");
        }
        using var stream = typeof(ApiCatalogLoader).Assembly.GetManifestResourceStream(EmbeddedSpecName)
            ?? throw new ApiCatalogLoadException("The bundled Tactical RMM OpenAPI spec is missing from the build.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return (buffer.ToArray(), "bundled");
    }
}

internal sealed class ApiCatalogLoadException : Exception {
    public ApiCatalogLoadException() {
    }

    public ApiCatalogLoadException(string message) : base(message) {
    }

    public ApiCatalogLoadException(string message, Exception innerException) : base(message, innerException) {
    }
}

internal sealed class ApiCatalogHostedService : BackgroundService {
    private readonly ApiCatalogLoader _loader;
    private readonly ApiCatalogService _service;
    private readonly ApiCatalogOptions _options;

    public ApiCatalogHostedService(ApiCatalogLoader loader, ApiCatalogService service, ApiCatalogOptions options) {
        _loader = loader;
        _service = service;
        _options = options;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_options.Enabled) {
            _service.SetDisabled();
            return;
        }
        await Task.Yield();
        _loader.Load();
    }
}
