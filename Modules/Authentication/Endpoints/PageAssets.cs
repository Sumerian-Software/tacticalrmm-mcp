using System.Collections.Frozen;
using System.Security.Cryptography;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

/// <summary>Stylesheets and fonts for the browser pages, embedded so they don't depend on the working directory.</summary>
internal static class PageAssets {
    private const string ResourcePrefix = "TacticalRmmMcp.Modules.Authentication.Assets.";

    private static readonly FrozenDictionary<string, Asset> Assets = new[] {
        Load("tokens.css", "text/css; charset=utf-8"),
        Load("signin.css", "text/css; charset=utf-8"),
        Load("FiraCode-Regular.woff2", "font/woff2"),
        Load("FiraCode-Medium.woff2", "font/woff2"),
        Load("FiraCode-SemiBold.woff2", "font/woff2")
    }.ToFrozenDictionary(a => a.Name, StringComparer.Ordinal);

    public static void MapPageAssets(this IEndpointRouteBuilder app) => app.MapGet("/signin/assets/{file}", Get);

    // Absolute, because a reverse proxy may expose only the /sso routes on the host that serves the SSO pages.
    internal static string Url(AppConfig config, string file) =>
        $"{AppConfigRuntime.ResolveAuthBaseUrl(config)}/signin/assets/{file}?v={Assets[file].Version}";

    private static IResult Get(HttpContext http, string file) {
        if (!Assets.TryGetValue(file, out var asset)) {
            return Results.NotFound();
        }
        var headers = http.Response.Headers;
        headers.CacheControl = "public, max-age=86400";
        headers.Remove("Pragma");
        // Browsers only load a font from another origin with CORS, and the SSO pages can be on another host.
        headers.AccessControlAllowOrigin = "*";
        return Results.Bytes(asset.Content, asset.ContentType);
    }

    private static Asset Load(string name, string contentType) {
        using var stream = typeof(PageAssets).Assembly.GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new InvalidOperationException($"Embedded page asset '{name}' is missing.");
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return new Asset(name, contentType, content, Convert.ToHexString(SHA256.HashData(content))[..12]);
    }

    private sealed record Asset(string Name, string ContentType, byte[] Content, string Version);
}
