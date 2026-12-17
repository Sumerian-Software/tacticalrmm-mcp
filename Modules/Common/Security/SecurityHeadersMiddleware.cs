namespace TacticalRmmMcp.Modules.Common.Security;

/// <summary>Stops the sign-in pages being framed (clickjacking) and keeps tokens out of caches.</summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next) {
    private static readonly string[] NoStorePaths = ["/signin", "/sso", "/authorize", "/token", "/register", "/login", "/callback"];

    public Task InvokeAsync(HttpContext context) {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        if (NoStorePaths.Any(p => context.Request.Path.StartsWithSegments(p))) {
            headers.CacheControl = "no-store";
            headers.Pragma = "no-cache";
        }
        return next(context);
    }
}
