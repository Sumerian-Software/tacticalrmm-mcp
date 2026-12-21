using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TacticalRmmMcp.Modules.AlertWorker;

/// <summary>
/// The worker as an MCP client of this server, so its calls get the same toolsets, write policy, visibility, redaction and
/// audit log as anyone else's, under the worker's own Tactical RMM user.
/// </summary>
internal sealed class McpLoopbackToolHost : IAlertToolHost {
    private readonly McpClient _client;

    private McpLoopbackToolHost(McpClient client) => _client = client;

    internal static async Task<McpLoopbackToolHost> ConnectAsync(
        Uri endpoint, string bearer, HttpClient http, ILoggerFactory loggerFactory, CancellationToken cancellationToken) {
        var transport = new HttpClientTransport(new HttpClientTransportOptions {
            Endpoint = endpoint,
            Name = AlertWorkerOptions.ClientId,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + bearer }
        }, http, loggerFactory, ownsHttpClient: false);
        var client = await McpClient.CreateAsync(transport, new McpClientOptions {
            ClientInfo = new Implementation { Name = AlertWorkerOptions.ClientId, Version = "1" }
        }, loggerFactory, cancellationToken).ConfigureAwait(false);
        return new McpLoopbackToolHost(client);
    }

    public async Task<IReadOnlyList<AlertToolSpec>> ListToolsAsync(CancellationToken cancellationToken) {
        var tools = await _client.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. tools.Select(t => new AlertToolSpec(t.Name, t.Description ?? "", t.JsonSchema))];
    }

    public async Task<(string Content, bool IsError)> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken) {
        var args = arguments.ValueKind == JsonValueKind.Object
            ? arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal)
            : [];
        try {
            var result = await _client.CallToolAsync(name, args, cancellationToken: cancellationToken).ConfigureAwait(false);
            var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
            return (text, result.IsError == true);
        } catch (McpException ex) {
            return (ex.Message, true);
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
