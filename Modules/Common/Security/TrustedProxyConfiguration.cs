using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;
using TacticalRmmMcp.Modules.Common.Models;
using IPNetwork = System.Net.IPNetwork;

namespace TacticalRmmMcp.Modules.Common.Security;

internal static class TrustedProxyConfiguration {
    private static readonly string[] DefaultTrustedCidrs = ["127.0.0.0/8", "::1/128"];

    internal static void Configure(IServiceCollection services) {
        var raw = AppSettings.Get("TRUSTED_PROXY_CIDRS");
        var disabled = string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase);
        var networks = disabled ? [] : Parse(raw);

        services.Configure<ForwardedHeadersOptions>(options => {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();

            if (disabled) {
                options.ForwardedHeaders = ForwardedHeaders.None;
                return;
            }

            foreach (var network in networks) {
                options.KnownIPNetworks.Add(network);
            }
        });
    }

    // ASP.NET Core trusts every sender when no proxy is listed, so a value that yields none must stop startup.
    private static List<IPNetwork> Parse(string? raw) {
        var entries = string.IsNullOrWhiteSpace(raw)
            ? DefaultTrustedCidrs
            : raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return entries.Length == 0 ? throw Invalid(raw) : [.. entries.Select(ParseEntry)];
    }

    private static IPNetwork ParseEntry(string entry) =>
        IPAddress.TryParse(entry, out var address)
            ? new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)
            : IPNetwork.TryParse(entry, out var network) ? network : throw Invalid(entry);

    private static InvalidOperationException Invalid(string? value) =>
        new($"TRUSTED_PROXY_CIDRS has an invalid value '{value}': use comma-separated IP addresses or CIDR ranges, or \"none\".");
}
