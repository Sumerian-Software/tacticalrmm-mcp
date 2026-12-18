using Microsoft.AspNetCore.Http;
using TacticalRmmMcp.Modules.Authentication.Endpoints;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.TacticalRmm.Events;
using TacticalRmmMcp.Modules.Triggers;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class SecurityPassTwoTests {
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Events_the_caller_cannot_see_never_fill_a_page() {
        var inbox = new MemoryEventInbox(new EventInboxOptions { Retention = TimeSpan.FromHours(2), MaxEntries = 100, ClaimTimeout = TimeSpan.FromMinutes(30) }, _clock);
        for (var i = 0; i < 5; i++) {
            await EventInboxContract.AppendAsync(inbox, EventInboxContract.Delivery("hidden-" + i, agent: "HiddenAgentIdForTestsAbcdefgh"));
        }
        await EventInboxContract.AppendAsync(inbox, EventInboxContract.Delivery("mine", agent: EventInboxContract.AgentId));

        var page = await inbox.ListAsync(EventInboxContract.Tenant,
            new EventQuery(null, null, EventInboxContract.Open, 2, e => e.AgentId == EventInboxContract.AgentId), CancellationToken.None);

        var entry = Assert.Single(page.Entries);
        Assert.Equal(EventInboxContract.AgentId, entry.AgentId);
        Assert.False(page.MoreAvailable);
    }

    [Fact]
    public void Manual_fires_are_capped_per_caller_and_per_trigger() {
        var limiter = new TriggerManualFireLimiter(_clock);
        for (var i = 0; i < TriggerManualFireLimiter.MaxFires; i++) {
            Assert.True(limiter.TryAcquire("t", "alice"));
        }

        Assert.False(limiter.TryAcquire("t", "alice"));
        Assert.True(limiter.TryAcquire("t", "bob"));
        for (var i = 0; i < TriggerManualFireLimiter.MaxFiresPerTrigger; i++) {
            limiter.TryAcquire("t", "caller-" + i);
        }
        Assert.False(limiter.TryAcquire("t", "carol"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryAcquire("t", "alice"));
    }

    [Fact]
    public void Username_attempts_are_reserved_up_front_and_refunded_when_the_password_was_not_tested() {
        var throttle = new LocalSignInThrottle(_clock);
        for (var i = 0; i < LocalSignInThrottle.MaxFailures; i++) {
            Assert.True(throttle.TryReserve("bob"));
        }

        Assert.False(throttle.TryReserve("BOB"));
        throttle.Refund("bob");
        Assert.True(throttle.TryReserve("bob"));
        Assert.True(throttle.IsLocked("bob"));
        _clock.Advance(LocalSignInThrottle.Window + TimeSpan.FromSeconds(1));
        Assert.False(throttle.IsLocked("bob"));
    }

    [Fact]
    public void Duplicate_session_cookies_are_counted_whatever_their_case() {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = "sessionid=victim; SESSIONID=attacker";

        Assert.Equal(2, SignInEndpoints.CookieCount(context.Request, "sessionid"));
    }

    [Fact]
    public async Task Triggers_fire_only_for_agents_and_alerts_the_caller_can_see() {
        var (triggers, _) = TriggerOptions.Parse("""{"triggers":[{"name":"t","events":["alert.failure"],"target_url":"https://runner.example.com/hook"}]}""");
        var options = new TriggerOptions { Enabled = true, Triggers = triggers };
        var handler = new StubHttpHandler {
            Responder = r => r.RequestUri!.AbsolutePath switch {
                "/agents/" => new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                    Content = new StringContent("""[{"agent_id":"VisibleAgentIdForTestsAbcdefg"}]""", System.Text.Encoding.UTF8, "application/json")
                },
                _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
            }
        };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        await fixture.SignInAsync("k");
        using var dispatcher = new TriggerDispatcher(options, new SingleHttpClientFactory(new HttpClient(new StubHttpHandler())), new TriggerMetrics(),
            _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<TriggerDispatcher>.Instance);

        async Task<string> Fire(string? agent, int? alert) => await Modules.Mcp.TacticalRmmMcpTools.TrmmTriggerFire(fixture.Config, fixture.Config.TacticalRmm, options,
            dispatcher, "t", record_id: alert, agent_id: agent, dry_run: false, clock: _clock, clientFactory: fixture.Factory, httpContextAccessor: fixture.ContextAccessor);

        var hiddenAgent = await Assert.ThrowsAsync<Modules.TacticalRmm.Services.ToolInputException>(() => Fire("HiddenAgentIdForTestsAbcdefgh", null));
        var hiddenAlert = await Assert.ThrowsAsync<Modules.TacticalRmm.Services.ToolInputException>(() => Fire(null, 77));

        Assert.Contains("isn't one you can see", hiddenAgent.Message, StringComparison.Ordinal);
        Assert.Contains("alert 77", hiddenAlert.Message, StringComparison.Ordinal);
        Assert.Contains("\"dry_run\":false", await Fire("VisibleAgentIdForTestsAbcdefg", null), StringComparison.Ordinal);
    }
}
