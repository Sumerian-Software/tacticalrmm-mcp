using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Proposals;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Modules.Triggers;

namespace TacticalRmmMcp.Modules.Mcp;

/// <summary>
/// MCP resources and resource templates for Tactical RMM agents, clients, alerts, the event inbox and
/// trigger routes, gated by <see cref="McpToolsets"/>.
/// </summary>
[McpServerResourceType]
internal sealed class TacticalRmmMcpResources {
    internal const string EventsInboxUri = "trmm://events/inbox";
    internal const string TriggersRoutesUri = "trmm://triggers/routes";
    internal const string ProposalsUri = "trmm://proposals";
    internal const string AgentTemplate = "trmm://agents/{agent_id}";
    internal const string ClientTemplate = "trmm://clients/{id}";
    internal const string AlertTemplate = "trmm://alerts/{id}";

    internal const string EventsInboxName = "events_inbox";
    internal const string TriggersRoutesName = "triggers_routes";
    internal const string ProposalsName = "proposals";
    internal const string AgentName = "agent";
    internal const string ClientName = "client";
    internal const string AlertName = "alert";

    internal static readonly IReadOnlyDictionary<string, string> ResourceToolsets =
        new Dictionary<string, string>(StringComparer.Ordinal) {
            [EventsInboxName] = McpToolsets.Events,
            [TriggersRoutesName] = McpToolsets.Triggers,
            [ProposalsName] = McpToolsets.Proposals,
            [AgentName] = McpToolsets.Agents,
            [ClientName] = McpToolsets.Clients,
            [AlertName] = McpToolsets.Alerts
        };

    internal static bool IsNameAllowed(string? name, McpToolsets toolsets) =>
        name is not null
        && ResourceToolsets.TryGetValue(name, out var required)
        && toolsets.EnabledToolsets.Contains(required);

    internal static bool IsUriAllowed(string? uri, McpToolsets toolsets) =>
        RequiredToolsetForUri(uri) is { } required && toolsets.EnabledToolsets.Contains(required);

    internal static string? RequiredToolsetForUri(string? uri) {
        if (string.IsNullOrWhiteSpace(uri)) {
            return null;
        }
        return uri switch {
            EventsInboxUri => McpToolsets.Events,
            TriggersRoutesUri => McpToolsets.Triggers,
            ProposalsUri => McpToolsets.Proposals,
            _ when uri.StartsWith("trmm://agents/", StringComparison.Ordinal) => McpToolsets.Agents,
            _ when uri.StartsWith("trmm://clients/", StringComparison.Ordinal) => McpToolsets.Clients,
            _ when uri.StartsWith("trmm://alerts/", StringComparison.Ordinal) => McpToolsets.Alerts,
            _ => null
        };
    }

    internal static string AgentUri(string agentId) => $"trmm://agents/{Uri.EscapeDataString(agentId)}";
    internal static string ClientUri(int id) => $"trmm://clients/{id.ToString(CultureInfo.InvariantCulture)}";
    internal static string AlertUri(int id) => $"trmm://alerts/{id.ToString(CultureInfo.InvariantCulture)}";

    [McpServerResource(UriTemplate = EventsInboxUri, Name = EventsInboxName, Title = "Tactical RMM Alert Event Inbox", MimeType = "application/json")]
    [Description("Open Tactical RMM alert webhook events (oldest first, ids and alert classification only).")]
    public static async Task<ResourceContents> ReadEventsInbox(
        IEventInbox inbox,
        EventInboxOptions options,
        TacticalRmmSettings config,
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken) {
        var json = await TacticalRmmMcpTools.TrmmEventsList(inbox, options, config, clientFactory, httpContextAccessor, appConfig,
                limit: 50, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return Text(EventsInboxUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = TriggersRoutesUri, Name = TriggersRoutesName, Title = "Outbound Event & Cron Triggers", MimeType = "application/json")]
    [Description("Configured outbound event and cron triggers from TRMM_TRIGGERS_FILE (secrets redacted).")]
    public static ResourceContents ReadTriggersRoutes(TriggerOptions options) {
        var json = TacticalRmmMcpTools.TrmmTriggersList(options);
        return Text(TriggersRoutesUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = ProposalsUri, Name = ProposalsName, Title = "Tactical RMM Proposals", MimeType = "application/json")]
    [Description("Pending proposals waiting for a person to approve or reject them, newest first.")]
    public static async Task<ResourceContents> ReadProposals(
        IProposalStore store,
        TacticalRmmSettings config,
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken) {
        var json = await TacticalRmmMcpTools.TrmmProposalList(store, config, clientFactory, httpContextAccessor, appConfig, limit: 50,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return Text(ProposalsUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = AgentTemplate, Name = AgentName, Title = "Tactical RMM Agent", MimeType = "application/json")]
    [Description("Read a Tactical RMM agent (endpoint) by agent_id with secret-like fields redacted.")]
    public static Task<ResourceContents> ReadAgent(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        string agent_id,
        CancellationToken cancellationToken) {
        var id = TacticalRmmWebhookEvents.AgentId(JsonSerializer.SerializeToElement(agent_id))
            ?? throw new McpException("agent_id is not a valid Tactical RMM agent id.");
        return ReadEntityAsync(clientFactory, httpContextAccessor, appConfig, AgentUri(id), $"/agents/{id}/",
            [TacticalRmmCacheTags.Agent(id)], TacticalRmmMcpTools.AgentDetailFields, cancellationToken);
    }

    [McpServerResource(UriTemplate = ClientTemplate, Name = ClientName, Title = "Tactical RMM Client", MimeType = "application/json")]
    [Description("Read a Tactical RMM client (customer) by id, with its sites.")]
    public static Task<ResourceContents> ReadClient(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(clientFactory, httpContextAccessor, appConfig, ClientUri(id), $"/clients/{Positive(id, "client id")}/",
            [TacticalRmmCacheTags.Client(id)], fields: null, cancellationToken);

    [McpServerResource(UriTemplate = AlertTemplate, Name = AlertName, Title = "Tactical RMM Alert", MimeType = "application/json")]
    [Description("Read a Tactical RMM alert by id.")]
    public static Task<ResourceContents> ReadAlert(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(clientFactory, httpContextAccessor, appConfig, AlertUri(id), $"/alerts/{Positive(id, "alert id")}/",
            [TacticalRmmCacheTags.Alert(id)], fields: null, cancellationToken);

    private static async Task<ResourceContents> ReadEntityAsync(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        string uri,
        string endpoint,
        string[] tags,
        string[]? fields,
        CancellationToken cancellationToken) {
        var client = await RequireClientAsync(clientFactory, httpContextAccessor, appConfig, cancellationToken).ConfigureAwait(false);
        try {
            var data = await client.GetCachedAsync<JsonElement>(TacticalRmmCacheTier.Entity, endpoint, null, tags, cancellationToken)
                .ConfigureAwait(false);
            var trimmed = fields is null ? data : TacticalRmmMcpTools.TrimFields(data, fields);
            var node = JsonSerializer.SerializeToNode(trimmed);
            ApiRedactor.Redact(node);
            var rendered = ApiOutputLimiter.Render(new JsonObject { ["data"] = node }, "data");
            return Text(uri, "application/json", rendered);
        } catch (TacticalRmmApiException ex) {
            throw new McpException($"Tactical RMM error: {ex.Message}");
        } catch (UnauthorizedAccessException) {
            throw new McpException($"Authentication required. Sign in at {TacticalRmmMcpConstants.GetLoginUrl(appConfig)}");
        }
    }

    private static async Task<TacticalRmmClient> RequireClientAsync(
        TacticalRmmClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken) {
        var client = await clientFactory.CreateClientAsync(httpContextAccessor?.HttpContext, cancellationToken).ConfigureAwait(false);
        return client ?? throw new McpException($"Authentication required. Sign in at {TacticalRmmMcpConstants.GetLoginUrl(appConfig)}");
    }

    private static int Positive(int id, string label) =>
        id > 0 ? id : throw new McpException($"{label} must be a positive integer.");

    private static TextResourceContents Text(string uri, string mimeType, string text) => new() {
        Uri = uri,
        MimeType = mimeType,
        Text = text
    };
}
