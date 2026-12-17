using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Catalog;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class CacheTests {
    private static readonly Lazy<(ApiCatalog Catalog, ApiCachePolicy Policy)> Loaded = new(() => {
        var overlay = ApiCatalogOverlay.LoadEmbedded();
        var service = new ApiCatalogService();
        new ApiCatalogLoader(service, overlay, TacticalRmmTestHelpers.ApiUrl, new ApiCatalogOptions(),
            NullLogger<ApiCatalogLoader>.Instance).Load();
        return (service.Catalog!, new ApiCachePolicy(overlay));
    });

    private static TacticalRmmCacheOptions Options(params (string Key, string Value)[] values) =>
        TacticalRmmCacheOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build());

    [Fact]
    public void Reference_and_list_tiers_are_on_by_default_and_the_setting_overrides_them() {
        Assert.Equal([TacticalRmmCacheTier.Reference, TacticalRmmCacheTier.List], Options().Tiers.Order());
        Assert.Equal([TacticalRmmCacheTier.Reference], Options(("TRMM_CACHE_TIERS", "reference")).Tiers);
        Assert.Empty(Options(("TRMM_CACHE_TIERS", "none")).Tiers);
    }

    [Theory]
    [InlineData("/scripts/", "Reference")]
    [InlineData("/scripts/12/", "Reference")]
    [InlineData("/scripts/snippets/", "Reference")]
    [InlineData("/alerts/templates/3/", "Reference")]
    [InlineData("/core/customfields/", "Reference")]
    [InlineData("/core/version/", "Reference")]
    [InlineData("/automation/policies/", "Reference")]
    [InlineData("/accounts/roles/2/", "Reference")]
    [InlineData("/agents/", "List")]
    [InlineData("/clients/", "List")]
    [InlineData("/agents/AgentOneIdForTestsAbcdefghij1234/", "Entity")]
    [InlineData("/alerts/5/", "Entity")]
    [InlineData("/automation/policies/overview/", "List")]
    [InlineData("/core/settings/", null)]
    [InlineData("/core/keystore/", null)]
    public void Raw_api_reads_get_a_tier_from_the_overlay(string path, string? tier) {
        var (catalog, policy) = Loaded.Value;
        var match = catalog.Match(path, "GET")[0];
        Assert.Equal(tier, policy.Read(match.Operation, match)?.Tier.ToString());
    }

    [Fact]
    public async Task List_scripts_and_list_agents_are_served_from_cache_on_repeat_calls() {
        var calls = new List<string>();
        var handler = new StubHttpHandler {
            Responder = r => {
                calls.Add(r.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""[{"id":1,"name":"Disk","agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}]""",
                        Encoding.UTF8, "application/json")
                };
            }
        };
        using var cache = new TacticalRmmReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler, readCache: cache);
        await fixture.SignInAsync("k");

        for (var i = 0; i < 2; i++) {
            await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config);
            await TacticalRmmMcpTools.TrmmListAgents(fixture.Factory, fixture.ContextAccessor, fixture.Config);
        }

        Assert.Equal(["/scripts/", "/agents/"], calls);
    }

    [Fact]
    public async Task The_agent_list_is_cached_trimmed_so_a_large_fleet_fits_the_entry_limit() {
        var heavy = new string('x', 4000);
        var calls = 0;
        var handler = new StubHttpHandler {
            Responder = _ => {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(
                        $$"""[{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01","status":"online","wmi_detail":"{{heavy}}","services":"{{heavy}}"}]""",
                        Encoding.UTF8, "application/json")
                };
            }
        };
        using var cache = new TacticalRmmReadCache(Options(("TRMM_CACHE_MAX_ENTRY_BYTES", "2000")), NullLoggerFactory.Instance);
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler, readCache: cache);
        await fixture.SignInAsync("k");

        await TacticalRmmMcpTools.TrmmListAgents(fixture.Factory, fixture.ContextAccessor, fixture.Config);
        var second = await TacticalRmmMcpTools.TrmmListAgents(fixture.Factory, fixture.ContextAccessor, fixture.Config);

        Assert.Equal(1, calls);
        Assert.Contains("web-01", second, StringComparison.Ordinal);
        Assert.DoesNotContain("wmi_detail", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_too_large_to_cache_is_fetched_every_time_and_logs_a_warning() {
        var calls = 0;
        var handler = new StubHttpHandler {
            Responder = _ => {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent($$"""[{"id":1,"name":"{{new string('x', 4000)}}"}]""", Encoding.UTF8, "application/json")
                };
            }
        };
        var logs = new RecordingLoggerFactory();
        using var cache = new TacticalRmmReadCache(Options(("TRMM_CACHE_MAX_ENTRY_BYTES", "2000")), logs);
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler, readCache: cache);
        await fixture.SignInAsync("k");

        await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config);
        await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config);

        Assert.Equal(2, calls);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("over the 2000-byte entry limit", StringComparison.Ordinal)
            && e.Message.Contains("TRMM_CACHE_MAX_ENTRY_BYTES", StringComparison.Ordinal));
    }

    [Fact]
    public void Entry_and_memory_limits_default_to_4_and_256_mb() {
        var options = Options();
        Assert.Equal(4L * 1024 * 1024, options.MaxEntryBytes);
        Assert.Equal(256L * 1024 * 1024, options.MemoryLimitBytes);
    }
}
