using StackExchange.Redis;
using TacticalRmmMcp.Modules.Proposals;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

internal static class ProposalStoreContract {
    internal const string Tenant = "https://api.example.com";
    internal static readonly DateTimeOffset Start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    internal static Proposal New(DateTimeOffset now, string? agentId = "AgentOne", TimeSpan? ttl = null) {
        var arguments = """{"agent_id":"AgentOne","service":"Spooler","action":"restart"}""";
        return new Proposal {
            Id = ProposalIds.NewId(),
            Code = ProposalIds.NewCode(),
            Tool = "trmm_service_action",
            Arguments = arguments,
            Summary = "restart service Spooler on agent AgentOne (web-01)",
            Reason = "Spooler stopped twice today",
            AgentId = agentId,
            ProposedBy = "user:runner",
            CreatedAt = now,
            ExpiresAt = now + (ttl ?? TimeSpan.FromHours(24)),
            Status = ProposalStatus.Pending,
            ContentHash = Proposal.Hash("trmm_service_action", arguments, "Spooler stopped twice today")
        };
    }

    internal static async Task Round_trips_by_id_and_code_and_lists_newest_first(IProposalStore store, ManualTimeProvider clock) {
        var first = New(clock.GetUtcNow());
        Assert.True(await store.CreateAsync(Tenant, first, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = New(clock.GetUtcNow(), agentId: null);
        Assert.True(await store.CreateAsync(Tenant, second, CancellationToken.None));

        var byId = await store.GetAsync(Tenant, first.Id, CancellationToken.None);
        var byCode = await store.GetAsync(Tenant, second.Code, CancellationToken.None);
        var list = await store.ListAsync(Tenant, new ProposalQuery(new HashSet<ProposalStatus> { ProposalStatus.Pending }, 10), CancellationToken.None);

        Assert.Equal(first with { }, byId);
        Assert.Equal(second.Id, byCode!.Id);
        Assert.Equal([second.Id, first.Id], list.Select(p => p.Id));
        Assert.Null(await store.GetAsync("https://other.example.com", first.Id, CancellationToken.None));
    }

    internal static async Task A_proposal_leaves_pending_only_once(IProposalStore store, ManualTimeProvider clock) {
        var proposal = New(clock.GetUtcNow());
        await store.CreateAsync(Tenant, proposal, CancellationToken.None);

        var begin = await store.TransitionAsync(Tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Executing, "user:alice", null,
            proposal.ContentHash, CancellationToken.None);
        var again = await store.TransitionAsync(Tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Executing, "user:bob", null,
            proposal.ContentHash, CancellationToken.None);
        var done = await store.TransitionAsync(Tenant, proposal.Id, ProposalStatus.Executing, ProposalStatus.Executed, "user:alice", "executed",
            null, CancellationToken.None);

        Assert.Equal(TransitionOutcome.Done, begin.Outcome);
        Assert.Equal(TransitionOutcome.WrongState, again.Outcome);
        Assert.Equal(TransitionOutcome.Done, done.Outcome);
        Assert.Equal(ProposalStatus.Executed, done.Proposal!.Status);
        Assert.Equal("user:alice", done.Proposal.DecidedBy);
        Assert.Equal("executed", done.Proposal.Detail);
        Assert.Equal(proposal.ContentHash, done.Proposal.ComputeHash());
    }

    internal static async Task Expired_and_mismatched_proposals_do_not_move(IProposalStore store, ManualTimeProvider clock) {
        var expiring = New(clock.GetUtcNow(), ttl: TimeSpan.FromHours(1));
        var other = New(clock.GetUtcNow());
        await store.CreateAsync(Tenant, expiring, CancellationToken.None);
        await store.CreateAsync(Tenant, other, CancellationToken.None);

        var mismatch = await store.TransitionAsync(Tenant, other.Id, ProposalStatus.Pending, ProposalStatus.Executing, "user:alice", null,
            new string('0', 64), CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(2));
        var expired = await store.TransitionAsync(Tenant, expiring.Id, ProposalStatus.Pending, ProposalStatus.Executing, "user:alice", null,
            expiring.ContentHash, CancellationToken.None);
        var listed = await store.ListAsync(Tenant, new ProposalQuery(new HashSet<ProposalStatus> { ProposalStatus.Expired }, 10), CancellationToken.None);

        Assert.Equal(TransitionOutcome.HashMismatch, mismatch.Outcome);
        Assert.Equal(TransitionOutcome.Expired, expired.Outcome);
        Assert.Equal(ProposalStatus.Expired, expired.Proposal!.Status);
        Assert.Equal([expiring.Id], listed.Select(p => p.Id));
        Assert.Equal(TransitionOutcome.NotFound, (await store.TransitionAsync(Tenant, ProposalIds.NewId(), ProposalStatus.Pending,
            ProposalStatus.Rejected, "user:alice", null, null, CancellationToken.None)).Outcome);
    }

    internal static async Task Creation_stops_at_the_pending_limit(IProposalStore store, ManualTimeProvider clock) {
        Assert.True(await store.CreateAsync(Tenant, New(clock.GetUtcNow()), CancellationToken.None));
        Assert.True(await store.CreateAsync(Tenant, New(clock.GetUtcNow()), CancellationToken.None));
        var third = New(clock.GetUtcNow());

        Assert.False(await store.CreateAsync(Tenant, third, CancellationToken.None));
        Assert.Null(await store.GetAsync(Tenant, third.Id, CancellationToken.None));
    }
}

public sealed class MemoryProposalStoreTests {
    private readonly ManualTimeProvider _clock = new(ProposalStoreContract.Start);

    private MemoryProposalStore Store(int maxPending = 200) => new(new ProposalOptions { MaxPending = maxPending }, _clock);

    [Fact]
    public Task Round_trips_by_id_and_code_and_lists_newest_first() =>
        ProposalStoreContract.Round_trips_by_id_and_code_and_lists_newest_first(Store(), _clock);

    [Fact]
    public Task A_proposal_leaves_pending_only_once() => ProposalStoreContract.A_proposal_leaves_pending_only_once(Store(), _clock);

    [Fact]
    public Task Expired_and_mismatched_proposals_do_not_move() => ProposalStoreContract.Expired_and_mismatched_proposals_do_not_move(Store(), _clock);

    [Fact]
    public Task Creation_stops_at_the_pending_limit() => ProposalStoreContract.Creation_stops_at_the_pending_limit(Store(maxPending: 2), _clock);
}

[Collection("ProcessState")]
public sealed class RedisProposalStoreTests : IAsyncLifetime {
    private readonly ManualTimeProvider _clock = new(ProposalStoreContract.Start);
    private ConnectionMultiplexer? _redis;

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

    private RedisProposalStore Store(int maxPending = 200) => new(_redis!, new ProposalOptions { MaxPending = maxPending }, _clock);

    [RedisFact]
    public Task Round_trips_by_id_and_code_and_lists_newest_first() =>
        ProposalStoreContract.Round_trips_by_id_and_code_and_lists_newest_first(Store(), _clock);

    [RedisFact]
    public Task A_proposal_leaves_pending_only_once() => ProposalStoreContract.A_proposal_leaves_pending_only_once(Store(), _clock);

    [RedisFact]
    public Task Expired_and_mismatched_proposals_do_not_move() => ProposalStoreContract.Expired_and_mismatched_proposals_do_not_move(Store(), _clock);

    [RedisFact]
    public Task Creation_stops_at_the_pending_limit() => ProposalStoreContract.Creation_stops_at_the_pending_limit(Store(maxPending: 2), _clock);

    [RedisFact]
    public async Task Two_replicas_racing_to_approve_run_it_once() {
        var proposal = ProposalStoreContract.New(_clock.GetUtcNow());
        await Store().CreateAsync(ProposalStoreContract.Tenant, proposal, CancellationToken.None);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Store().TransitionAsync(ProposalStoreContract.Tenant, proposal.Id,
            ProposalStatus.Pending, ProposalStatus.Executing, $"user:{i}", null, proposal.ContentHash, CancellationToken.None)));

        Assert.Single(outcomes, o => o.Outcome == TransitionOutcome.Done);
    }
}
