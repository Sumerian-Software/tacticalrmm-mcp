using System.Globalization;

namespace TacticalRmmMcp.Modules.TacticalRmm.Caching;

/// <summary>Tenant-wide invalidation tags: one agent's write evicts every agent's cached copy.</summary>
internal static class TacticalRmmCacheTags {
    internal const string AgentsArea = "agents";
    internal const string ClientsArea = "clients";
    internal const string AlertsArea = "alerts";
    internal const string ChecksArea = "checks";
    internal const string TasksArea = "tasks";
    internal const string ScriptsArea = "scripts";
    internal const string SoftwareArea = "software";
    internal const string WinUpdateArea = "winupdate";
    internal const string ServicesArea = "services";
    internal const string AutomationArea = "automation";
    internal const string CoreArea = "core";
    internal const string LogsArea = "logs";

    internal const string Sql = "c:sql";
    internal const string Mutable = "c:mutable";

    private const string CollectionPrefix = "c:";
    private const string EntityPrefix = "e:";
    private const string ResourcePrefix = "r:";

    internal static readonly string Agents = Collection(AgentsArea);
    internal static readonly string Clients = Collection(ClientsArea);
    internal static readonly string Alerts = Collection(AlertsArea);
    internal static readonly string Checks = Collection(ChecksArea);
    internal static readonly string Tasks = Collection(TasksArea);
    internal static readonly string Scripts = Collection(ScriptsArea);

    private static readonly HashSet<string> NonResources = new(StringComparer.Ordinal) { "sql", "mutable" };

    private static readonly HashSet<string> WebhookResources = new(StringComparer.Ordinal) {
        Name(AlertsArea), Name(ChecksArea)
    };

    internal static string Name(string area) => area.Trim().ToLowerInvariant();

    internal static string Collection(string area) => CollectionPrefix + Name(area);

    internal static string Entity(string area, string id) => EntityPrefix + Name(area) + ":" + CanonicalId(id);

    internal static string Entity(string area, int id) => Entity(area, id.ToString(CultureInfo.InvariantCulture));

    /// <summary>Carried by every entry tagged with the area's collection or entity tags, so it evicts all of them.</summary>
    internal static string Resource(string area) => ResourcePrefix + Name(area);

    internal static string Agent(string agentId) => Entity(AgentsArea, agentId);

    internal static string Client(int id) => Entity(ClientsArea, id);

    internal static string Alert(int id) => Entity(AlertsArea, id);

    internal static string Check(int id) => Entity(ChecksArea, id);

    internal static string Identity(string sessionId) => "i:" + sessionId;

    internal static string CanonicalId(string id) {
        var trimmed = id.Trim();
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n.ToString(CultureInfo.InvariantCulture)
            : trimmed;
    }

    /// <summary>The resource a <c>c:</c>, <c>e:</c> or <c>r:</c> tag belongs to, or null for any other tag.</summary>
    internal static string? ResourceOf(string tag) {
        string rest;
        if (tag.StartsWith(EntityPrefix, StringComparison.Ordinal)) {
            var separator = tag.IndexOf(':', EntityPrefix.Length);
            rest = separator < 0 ? "" : tag[EntityPrefix.Length..separator];
        } else if (tag.StartsWith(CollectionPrefix, StringComparison.Ordinal) || tag.StartsWith(ResourcePrefix, StringComparison.Ordinal)) {
            rest = tag[2..];
        } else {
            return null;
        }
        return rest.Length == 0 || NonResources.Contains(rest) ? null : rest;
    }

    /// <summary>True when every tag names a record type that Tactical RMM webhooks report changes to.</summary>
    internal static bool IsWebhookCovered(IReadOnlyCollection<string> tags) =>
        tags.Count > 0 && tags.All(t => ResourceOf(t) is { } resource && WebhookResources.Contains(resource));
}
