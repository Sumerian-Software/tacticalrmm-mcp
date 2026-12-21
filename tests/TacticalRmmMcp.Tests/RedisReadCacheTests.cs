using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Caching;
using TacticalRmmMcp.Modules.TacticalRmm.Endpoints;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public sealed class RedisReadCacheTests : IAsyncLifetime {
    private const string Tenant = "https://api.example.com";
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";

    private readonly IDataProtectionProvider _dp = DataProtectionProvider.Create("TacticalRmmMcp.Tests");
    private ConnectionMultiplexer? _redis;
    private int _fetches;

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(_redis.GetDatabase().Database);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
    }

    private static TacticalRmmCacheOptions Options(string tiers = "reference,entity,list") =>
        TacticalRmmCacheOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TRMM_CACHE"] = "redis", ["TRMM_CACHE_TIERS"] = tiers })
            .Build());

    private TacticalRmmReadCache Pod(TacticalRmmCacheOptions? options = null) =>
        new(options ?? Options(), NullLoggerFactory.Instance, _redis, _dp);

    private Task<string> ReadAsync(
        TacticalRmmReadCache pod, string session, TacticalRmmCacheTier tier, string operation, IReadOnlyCollection<string> tags,
        string? value = null) =>
        pod.GetOrFetchAsync(Tenant, session, tier, operation, "", tags, _ => {
            var call = Interlocked.Increment(ref _fetches);
            return Task.FromResult(value ?? $"{session}:{call}");
        }, CancellationToken.None);

    private static readonly string[] AgentTags = [TacticalRmmCacheTags.Agent(AgentId), TacticalRmmCacheTags.Agents];

    private async Task<List<string>> KeysAsync(string pattern) {
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(_redis.GetDatabase().Database, pattern)) {
            keys.Add(key.ToString());
        }
        return keys;
    }

    // HybridCache returns to the caller before its Redis write completes.
    private async Task WaitForEntriesAsync(int count) {
        for (var i = 0; i < 100; i++) {
            if ((await KeysAsync(EncryptedRedisDistributedCache.KeyPrefix + "*")).Count >= count) {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"Expected {count} cache entries in Redis.");
    }

    [RedisFact]
    public async Task Redis_holds_only_hashed_keys_and_encrypted_values() {
        const string session = "session-marker-4d1e";
        const string payload = "PAYLOAD-MARKER-7f3c";
        using var pod = Pod();

        await pod.GetOrFetchAsync(Tenant, session, TacticalRmmCacheTier.Entity, $"/agents/{AgentId}/", "search=needle-term", AgentTags,
            _ => Task.FromResult(payload), CancellationToken.None);
        await pod.InvalidateAsync(Tenant, [TacticalRmmCacheTags.Alerts], CancellationToken.None);
        await WaitForEntriesAsync(1);

        var db = _redis!.GetDatabase();
        var keys = await KeysAsync("tacticalrmm:cache:*");
        string[] secrets = [AgentId, "needle", "api.example.com", session, payload, "agents", "alerts"];

        Assert.Contains(keys, k => k.StartsWith(EncryptedRedisDistributedCache.KeyPrefix, StringComparison.Ordinal));
        Assert.Contains(keys, k => k.StartsWith(RedisCacheGenerations.KeyPrefix, StringComparison.Ordinal));
        var protector = _dp.CreateProtector(EncryptedRedisDistributedCache.ProtectorPurpose);
        foreach (var key in keys) {
            Assert.Matches("^tacticalrmm:cache:[gv]:[0-9a-f]+$", key);
            byte[] raw = (await db.StringGetAsync(key))!;
            var text = Encoding.UTF8.GetString(raw);
            Assert.DoesNotContain(secrets, s => key.Contains(s, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(secrets, s => text.Contains(s, StringComparison.OrdinalIgnoreCase));
            if (key.StartsWith(EncryptedRedisDistributedCache.KeyPrefix, StringComparison.Ordinal)) {
                Assert.Contains(payload, Encoding.UTF8.GetString(protector.Unprotect(raw)), StringComparison.Ordinal);
            } else {
                Assert.Matches("^[0-9A-F]{24}$", text);
            }
        }
    }

    [RedisFact]
    public async Task Replicas_share_entries_and_a_write_on_one_evicts_on_the_other() {
        using var podA = Pod();
        using var podB = Pod();
        var operation = $"/agents/{AgentId}/";

        await ReadAsync(podA, "s1", TacticalRmmCacheTier.Entity, operation, AgentTags);
        await WaitForEntriesAsync(1);
        await ReadAsync(podB, "s1", TacticalRmmCacheTier.Entity, operation, AgentTags);
        Assert.Equal(1, _fetches);

        await podA.InvalidateAsync(Tenant, [TacticalRmmCacheTags.Agent(AgentId)], CancellationToken.None);
        var afterWrite = await ReadAsync(podB, "s1", TacticalRmmCacheTier.Entity, operation, AgentTags);

        Assert.Equal(2, _fetches);
        Assert.Equal("s1:2", afterWrite);
    }

    [RedisFact]
    public async Task A_write_evicts_only_the_records_it_names() {
        using var podA = Pod();
        using var podB = Pod();
        string[] scriptTags = [TacticalRmmCacheTags.Scripts];

        await ReadAsync(podB, "s1", TacticalRmmCacheTier.Entity, $"/agents/{AgentId}/", AgentTags);
        await ReadAsync(podB, "s1", TacticalRmmCacheTier.Reference, "/scripts/", scriptTags);
        await podA.InvalidateAsync(Tenant, [TacticalRmmCacheTags.Agent(AgentId)], CancellationToken.None);
        await ReadAsync(podB, "s1", TacticalRmmCacheTier.Entity, $"/agents/{AgentId}/", AgentTags);
        await ReadAsync(podB, "s1", TacticalRmmCacheTier.Reference, "/scripts/", scriptTags);

        Assert.Equal(3, _fetches);
    }

    [RedisFact]
    public async Task Users_are_isolated_in_the_shared_layer() {
        using var podA = Pod();
        using var podB = Pod();

        await ReadAsync(podA, "alice", TacticalRmmCacheTier.List, "/agents/", [TacticalRmmCacheTags.Agents]);
        await WaitForEntriesAsync(1);
        var bobs = await ReadAsync(podB, "bob", TacticalRmmCacheTier.List, "/agents/", [TacticalRmmCacheTags.Agents]);

        Assert.Equal(2, _fetches);
        Assert.StartsWith("bob:", bobs, StringComparison.Ordinal);
    }

    [RedisFact]
    public async Task An_untyped_write_evicts_mutable_reads_for_every_session_but_keeps_reference_data() {
        using var podA = Pod();
        using var podB = Pod();
        string[] scriptTags = [TacticalRmmCacheTags.Scripts];

        await ReadAsync(podB, "alice", TacticalRmmCacheTier.List, "/agents/", [TacticalRmmCacheTags.Agents]);
        await ReadAsync(podB, "alice", TacticalRmmCacheTier.Reference, "/scripts/", scriptTags);
        await podA.InvalidateAfterUntypedWriteAsync(Tenant, "bob", CancellationToken.None);
        await ReadAsync(podB, "alice", TacticalRmmCacheTier.List, "/agents/", [TacticalRmmCacheTags.Agents]);
        await ReadAsync(podB, "alice", TacticalRmmCacheTier.Reference, "/scripts/", scriptTags);

        Assert.Equal(3, _fetches);
    }

    [RedisFact]
    public async Task Clearing_a_session_on_one_replica_evicts_only_that_session_on_the_other() {
        using var podA = Pod();
        using var podB = Pod();

        await ReadAsync(podB, "alice", TacticalRmmCacheTier.Reference, "/scripts/", [TacticalRmmCacheTags.Scripts]);
        await ReadAsync(podB, "bob", TacticalRmmCacheTier.Reference, "/scripts/", [TacticalRmmCacheTags.Scripts]);
        await podA.ClearSessionAsync(Tenant, "alice", CancellationToken.None);
        await ReadAsync(podB, "alice", TacticalRmmCacheTier.Reference, "/scripts/", [TacticalRmmCacheTags.Scripts]);
        await ReadAsync(podB, "bob", TacticalRmmCacheTier.Reference, "/scripts/", [TacticalRmmCacheTags.Scripts]);

        Assert.Equal(3, _fetches);
    }

    [RedisFact]
    public async Task Webhook_covered_reads_live_for_the_webhook_ttl_and_a_webhook_on_one_replica_evicts_on_the_other() {
        Environment.SetEnvironmentVariable(TacticalRmmWebhookEndpoint.WebhookSecretEnv, new string('s', TacticalRmmWebhookEndpoint.MinSecretLength));
        try {
            var options = Options("reference");
            using var podA = Pod(options);
            using var podB = Pod(options);
            string[] alertTags = [TacticalRmmCacheTags.Alerts];

            await ReadAsync(podA, "s1", TacticalRmmCacheTier.List, "/alerts/", alertTags);
            await WaitForEntriesAsync(1);
            var key = Assert.Single(await KeysAsync(EncryptedRedisDistributedCache.KeyPrefix + "*"));
            var ttl = await _redis!.GetDatabase().KeyTimeToLiveAsync(key);
            Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(800), TimeSpan.FromSeconds(900));

            await ReadAsync(podB, "s1", TacticalRmmCacheTier.List, "/alerts/", alertTags);
            Assert.Equal(1, _fetches);

            await TacticalRmmWebhookEndpoint.EvictAsync(podA, Tenant,
                Encoding.UTF8.GetBytes($$"""{"event":"alert_failure","alert_id":5,"agent_id":"{{AgentId}}"}"""), CancellationToken.None);
            await ReadAsync(podB, "s1", TacticalRmmCacheTier.List, "/alerts/", alertTags);
            Assert.Equal(2, _fetches);
        } finally {
            Environment.SetEnvironmentVariable(TacticalRmmWebhookEndpoint.WebhookSecretEnv, null);
        }
    }

    [RedisFact]
    public async Task A_typed_tool_write_on_one_replica_evicts_tool_reads_on_the_other() {
        var calls = new List<string>();
        var handler = new StubHttpHandler {
            Responder = r => {
                calls.Add(r.Method + " " + r.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(
                        $$"""[{"id":5,"agent_id":"{{AgentId}}","hostname":"web-01","severity":"error","alert_type":"check","message":"m"}]""",
                        Encoding.UTF8, "application/json")
                };
            }
        };
        using var podA = Pod();
        using var podB = Pod();
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler, readCache: podA);
        var factoryB = fixture.CreateFactory(podB);
        await fixture.SignInAsync("knox_shared");

        await TacticalRmmMcpTools.TrmmListAgents(factoryB, fixture.ContextAccessor, fixture.Config);
        await TacticalRmmMcpTools.TrmmListAgents(factoryB, fixture.ContextAccessor, fixture.Config);
        await TacticalRmmMcpTools.TrmmSetMaintenanceMode(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            new ApiPolicy(new ApiPolicyOptions()), enabled: true, agent_id: AgentId);
        await TacticalRmmMcpTools.TrmmListAgents(factoryB, fixture.ContextAccessor, fixture.Config);

        Assert.Contains($"PUT /agents/{AgentId}/", calls);
        Assert.Equal(2, calls.Count(c => c == "GET /agents/"));
    }
}
