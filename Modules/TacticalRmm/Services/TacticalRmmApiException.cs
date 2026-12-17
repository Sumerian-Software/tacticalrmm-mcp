using System.Net;

namespace TacticalRmmMcp.Modules.TacticalRmm.Services;

/// <summary>
/// A failed Tactical RMM call. The message carries only the operation and status code, never the
/// response body, so it is safe to show to MCP clients.
/// </summary>
internal sealed class TacticalRmmApiException : HttpRequestException {
    public TacticalRmmApiException() { }

    public TacticalRmmApiException(string message) : base(message) { }

    public TacticalRmmApiException(string message, Exception innerException) : base(message, innerException) { }

    public TacticalRmmApiException(string message, HttpStatusCode statusCode) : base(message, inner: null, statusCode) { }
}
