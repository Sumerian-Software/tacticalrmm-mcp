using Microsoft.AspNetCore.Http.Features;

namespace TacticalRmmMcp.Modules.Common.Security;

/// <summary>
/// Caps request bodies on the sign-in and OAuth endpoints, and reads the /token form before rate limiting so its
/// client_id is available without blocking a thread on a slow sender.
/// </summary>
internal sealed class AuthRequestLimits(RequestDelegate next) {
    internal const int MaxBodyBytes = 64 * 1024;
    internal static readonly TimeSpan FormReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] Paths = ["/token", "/register", "/signin", "/sso", "/authorize"];

    public async Task InvokeAsync(HttpContext context) {
        if (!Array.Exists(Paths, p => context.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase))) {
            await next(context).ConfigureAwait(false);
            return;
        }
        if (context.Request.ContentLength > MaxBodyBytes) {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) {
            limit.MaxRequestBodySize = MaxBodyBytes;
        }
        if (context.Request.Path.StartsWithSegments("/token", StringComparison.OrdinalIgnoreCase)
            && context.Request.HasFormContentType && !await TryReadFormAsync(context).ConfigureAwait(false)) {
            return;
        }
        await next(context).ConfigureAwait(false);
    }

    private static async Task<bool> TryReadFormAsync(HttpContext context) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(FormReadTimeout);
        try {
            await context.Request.ReadFormAsync(timeout.Token).ConfigureAwait(false);
            return true;
        } catch (OperationCanceledException) {
            context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
        } catch (BadHttpRequestException ex) {
            context.Response.StatusCode = ex.StatusCode;
        } catch (Exception ex) when (ex is InvalidDataException or IOException) {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        return false;
    }
}
