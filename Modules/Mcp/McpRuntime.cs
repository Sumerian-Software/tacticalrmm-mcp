using System.Reflection;

namespace TacticalRmmMcp.Modules.Mcp;

internal enum McpHostMode {
    DesktopStdio,
    Http
}

/// <summary>Set once in Program.cs before the host is built.</summary>
internal static class McpRuntime {
    internal static McpHostMode HostMode { get; set; } = McpHostMode.Http;

    internal const string ServerName = "tacticalrmm-mcp";

    /// <summary>The build's version: the release tag in published images, <c>0.0.0-dev</c> otherwise.</summary>
    internal static string Version { get; } =
        typeof(McpRuntime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is { Length: > 0 } version
            ? version
            : "0.0.0-dev";
}
