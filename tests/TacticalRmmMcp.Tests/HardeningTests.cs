using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Metrics;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Common.Security;
using TacticalRmmMcp.Modules.Hosting;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class HardeningTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly ClientRegistrationStore _clients;
    private readonly ServiceProvider _services;

    public HardeningTests() {
        Directory.CreateDirectory(_dir);
        var config = new AppConfig { AuthBaseUrl = "http://localhost", TacticalRmm = new TacticalRmmSettings { TokenStorePath = Path.Combine(_dir, "tokens.json") } };
        _clients = new ClientRegistrationStore(
            config, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))),
            NullLogger<ClientRegistrationStore>.Instance);
        _services = new ServiceCollection().AddSingleton(_clients).BuildServiceProvider();
    }

    [Fact]
    public void Caller_chosen_client_ids_and_bearers_do_not_get_their_own_rate_limit_bucket() {
        var plain = HostingSetup.ResolveOAuthPartitionKey(Request());
        var bogusClient = HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=" + Guid.NewGuid()));
        var bearer = Request();
        bearer.Request.Headers.Authorization = "Bearer " + Guid.NewGuid();

        Assert.Equal("ip:203.0.113.7", plain);
        Assert.Equal(plain, bogusClient);
        Assert.Equal(plain, HostingSetup.ResolveOAuthPartitionKey(bearer));
    }

    [Fact]
    public async Task A_registered_client_id_gets_its_own_token_bucket_but_not_on_browser_sign_in_pages() {
        await _clients.AddAsync(new RegisteredClient {
            ClientId = "registered", RedirectUris = ["https://claude.ai/api/mcp/auth_callback"], CreatedAt = 1
        });

        Assert.Equal("ip:203.0.113.7|cid:registered", HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=registered", "/token")));
        Assert.Equal("ip:203.0.113.7", HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=registered", "/signin/local")));
        Assert.Equal("ip:203.0.113.7", HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=registered", "/authorize")));
    }

    [Theory]
    [InlineData(null, "Bearer anything", false)]
    [InlineData("s3cret", "Bearer wrong", false)]
    [InlineData("s3cret", "", false)]
    [InlineData("s3cret", "Bearer s3cret", true)]
    public void Metrics_require_the_configured_token(string? token, string header, bool expected) {
        Environment.SetEnvironmentVariable("MCP_METRICS_TOKEN", token);
        try {
            var ctx = Request();
            ctx.Request.Headers.Authorization = header;
            Assert.Equal(expected, MetricsEndpoint.IsAuthorized(ctx));
        } finally {
            Environment.SetEnvironmentVariable("MCP_METRICS_TOKEN", null);
        }
    }

    [Theory]
    [InlineData("/api/Users?search=jane@client.example", "/api/Users")]
    [InlineData("/api/Tickets\r\nFAKE LOG LINE", "/api/TicketsFAKE LOG LINE")]
    public void Logged_endpoints_drop_the_query_string_and_line_breaks(string endpoint, string expected) {
        Assert.Equal(expected, LogValue.Path(endpoint));
    }

    [Theory]
    [InlineData("http://localhost:53576/callback", true)]
    [InlineData("http://localhost/callback", true)]
    [InlineData("http://127.0.0.1:53576/callback", false)]
    [InlineData("http://localhost:53576/other", false)]
    [InlineData("https://localhost:53576/callback", false)]
    [InlineData("https://claude.ai/api/mcp/auth_callback", true)]
    [InlineData("https://claude.ai:8443/api/mcp/auth_callback", false)]
    public void An_allowlisted_loopback_callback_matches_on_any_port_and_nothing_else_loosens(string redirect, bool allowed) {
        var policy = new DcrRedirectUriAllowlist.Policy(true,
            ["http://localhost/callback", "https://claude.ai/api/mcp/auth_callback"], 0);

        Assert.Equal(allowed, policy.Allows(redirect));
    }

    [Fact]
    public void Log_values_lose_every_control_and_line_separator_character() =>
        Assert.Equal("ab[31mcde", LogValue.Clean("a\rb\u001b[31mc\u2028d\u0085e\n"));

    [Theory]
    [InlineData("https://api.example.com", true)]
    [InlineData("http://localhost:3000", true)]
    [InlineData("http://127.0.0.1:8000", true)]
    [InlineData("http://api.example.com", false)]
    public void Cleartext_urls_are_refused_unless_they_stay_on_this_machine(string address, bool accepted) {
        var check = () => HttpStartupGuards.EnsureUrlsUseTls(("TRMM_URL", address));
        if (accepted) {
            check();
        } else {
            Assert.Contains("TRMM_URL", Assert.Throws<InvalidOperationException>(check).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Only_loopback_proxies_are_trusted_unless_configured_and_forwarded_host_is_ignored() {
        var previous = Environment.GetEnvironmentVariable("TRUSTED_PROXY_CIDRS");
        Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", null);
        try {
            var services = new ServiceCollection();
            TrustedProxyConfiguration.Configure(services);
            using var provider = services.BuildServiceProvider();
            var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
            Assert.All(options.KnownIPNetworks, n => Assert.True(IPAddress.IsLoopback(n.BaseAddress)));
            Assert.DoesNotContain(options.KnownIPNetworks, n => n.Contains(IPAddress.Parse("10.1.2.3")));
        } finally {
            Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", previous);
        }
    }

    private DefaultHttpContext Request(string query = "", string path = "/token") {
        var ctx = new DefaultHttpContext { RequestServices = _services };
        ctx.Request.Path = path;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        ctx.Request.QueryString = new QueryString(query);
        return ctx;
    }

    public void Dispose() {
        _services.Dispose();
        _clients.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static ForwardedHeadersOptions ProxyOptions(string? value) {
        var previous = Environment.GetEnvironmentVariable("TRUSTED_PROXY_CIDRS");
        Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", value);
        try {
            var services = new ServiceCollection();
            TrustedProxyConfiguration.Configure(services);
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ForwardedHeadersOptions>>().Value;
        } finally {
            Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", previous);
        }
    }

    [Fact]
    public void A_plain_proxy_address_trusts_only_that_address() {
        var network = Assert.Single(ProxyOptions("10.0.0.5").KnownIPNetworks);

        Assert.True(network.Contains(IPAddress.Parse("10.0.0.5")));
        Assert.False(network.Contains(IPAddress.Parse("10.0.0.6")));
    }

    [Theory]
    [InlineData("10.0.0.0/8,proxy.example")]
    [InlineData("10.0.0.0/99")]
    [InlineData(",")]
    public void An_unreadable_proxy_entry_stops_startup(string value) =>
        Assert.Contains("TRUSTED_PROXY_CIDRS", Assert.Throws<InvalidOperationException>(() => ProxyOptions(value)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task New_registrations_evict_clients_nobody_signed_in_through_and_never_the_others() {
        RegisteredClient Client(string id, long at) =>
            new() { ClientId = id, RedirectUris = ["https://claude.ai/api/mcp/auth_callback"], CreatedAt = at, LastUsedAt = at };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _clients.AddAsync(Client("in-use", now - 1000));
        _clients.MarkSignedIn("in-use");
        await _clients.AddAsync(Client("unused", now - 500));
        await Task.WhenAll(Enumerable.Range(0, 1000).Select(i => _clients.AddAsync(Client("flood-" + i, now + 60_000 + i))));

        Assert.True(_clients.Contains("in-use"));
        Assert.False(_clients.Contains("unused"));
        Assert.True(_clients.Count <= 1000);
    }
}
