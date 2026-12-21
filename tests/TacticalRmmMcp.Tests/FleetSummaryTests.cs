using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public sealed class FleetSummaryTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Tactical {
        public ConcurrentQueue<string> Requests { get; } = new();
        public string Agents { get; init; } = "[]";
        public Func<string, (HttpStatusCode, string)?> Checks { get; init; } = _ => null;

        public StubHttpHandler Handler => new() {
            Responder = r => {
                var path = r.RequestUri!.PathAndQuery;
                Requests.Enqueue(path);
                var (status, body) = path.StartsWith("/agents/?", StringComparison.Ordinal) || path == "/agents/"
                    ? (HttpStatusCode.OK, Agents)
                    : path.EndsWith("/checks/", StringComparison.Ordinal) ? Checks(path.Split('/')[2]) ?? (HttpStatusCode.OK, "[]")
                    : (HttpStatusCode.OK, "{}");
                return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        };
    }

    private static string Agent(string id, string client, string status = "online", string? lastSeen = null, bool reboot = false,
        bool patches = false, bool maintenance = false, int failing = 0) =>
        JsonSerializer.Serialize(new {
            agent_id = id, hostname = "host-" + id, client_name = client, site_name = "Main", status,
            last_seen = lastSeen ?? Now.AddHours(-1).ToString("O"), needs_reboot = reboot, has_patches_pending = patches,
            maintenance_mode = maintenance, checks = new { total = 5, passing = 5 - failing, failing, warning = 0, info = 0 }
        });

    private static string FailingCheck(string type, string name) =>
        JsonSerializer.Serialize(new { id = 1, check_type = type, readable_desc = name, check_result = new { status = "failing" } });

    private static string PassingCheck(string type, string name) =>
        JsonSerializer.Serialize(new { id = 2, check_type = type, readable_desc = name, check_result = new { status = "passing" } });

    private static async Task<JsonElement> SummaryAsync(Tactical tactical, int? clientId = null, int? siteId = null, bool checkDetails = true,
        IProgress<ProgressNotificationValue>? progress = null) {
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(tactical.Handler);
        await fixture.SignInAsync("knox_tok");
        return JsonElement.Parse(await TacticalRmmMcpTools.TrmmFleetSummary(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            client_id: clientId, site_id: siteId, check_details: checkDetails, progress: progress, clock: new ManualTimeProvider(Now)));
    }

    [Fact]
    public async Task Counts_roll_up_per_client_and_in_total_with_the_worst_client_first() {
        var tactical = new Tactical {
            Agents = "[" + string.Join(",",
                Agent("a1", "Acme"),
                Agent("a2", "Acme", maintenance: true),
                Agent("b1", "Globex", status: "offline", lastSeen: Now.AddDays(-10).ToString("O"), patches: true),
                Agent("b2", "Globex", status: "overdue", reboot: true, failing: 2)) + "]"
        };

        var summary = await SummaryAsync(tactical, checkDetails: false);

        var totals = summary.GetProperty("totals");
        Assert.Equal(4, totals.GetProperty("agents").GetInt32());
        Assert.Equal(2, totals.GetProperty("online").GetInt32());
        Assert.Equal(1, totals.GetProperty("offline").GetInt32());
        Assert.Equal(1, totals.GetProperty("overdue").GetInt32());
        Assert.Equal(1, totals.GetProperty("stale").GetInt32());
        Assert.Equal(1, totals.GetProperty("needs_reboot").GetInt32());
        Assert.Equal(1, totals.GetProperty("patches_pending").GetInt32());
        Assert.Equal(1, totals.GetProperty("maintenance_mode").GetInt32());
        Assert.Equal(1, totals.GetProperty("failing_checks").GetInt32());
        var clients = summary.GetProperty("by_client").EnumerateArray().ToList();
        Assert.Equal(["Globex", "Acme"], clients.Select(c => c.GetProperty("client").GetString()));
        Assert.Equal(2, clients[0].GetProperty("agents").GetInt32());
        Assert.Equal("all clients", summary.GetProperty("scope").GetString());
        Assert.False(summary.TryGetProperty("failing_checks", out _));
        Assert.DoesNotContain(tactical.Requests, r => r.EndsWith("/checks/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failing_checks_are_grouped_by_type_across_agents_and_healthy_agents_are_not_read() {
        var tactical = new Tactical {
            Agents = "[" + string.Join(",", Agent("a1", "Acme", failing: 2), Agent("a2", "Acme", failing: 1), Agent("a3", "Acme")) + "]",
            Checks = id => id switch {
                "a1" => (HttpStatusCode.OK, $"[{FailingCheck("diskspace", "Disk C: < 10%")},{FailingCheck("ping", "Ping gateway")}]"),
                "a2" => (HttpStatusCode.OK, $"[{FailingCheck("diskspace", "Disk C: < 10%")},{PassingCheck("cpuload", "CPU")}]"),
                _ => null
            }
        };
        var reported = new List<ProgressNotificationValue>();

        var summary = await SummaryAsync(tactical, progress: new SyncProgress(reported.Add));

        var groups = summary.GetProperty("failing_checks").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal("Disk C: < 10%", groups[0].GetProperty("check").GetString());
        Assert.Equal(2, groups[0].GetProperty("agents").GetInt32());
        Assert.Equal(["host-a1", "host-a2"], groups[0].GetProperty("examples").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("ping", groups[1].GetProperty("check_type").GetString());
        Assert.Equal(2, summary.GetProperty("checked_agents").GetInt32());
        Assert.False(summary.TryGetProperty("unchecked_agents", out _));
        Assert.DoesNotContain("/agents/a3/checks/", tactical.Requests);
        Assert.Contains(reported, p => p.Message?.Contains("of 2 agents", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Check_reads_are_capped_and_unreadable_agents_are_reported() {
        var many = Enumerable.Range(1, TacticalRmmMcpTools.FleetMaxCheckedAgents + 5)
            .Select(i => Agent("x" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "Acme", failing: 1));
        var tactical = new Tactical {
            Agents = "[" + string.Join(",", many) + "]",
            Checks = id => id == "x1" ? (HttpStatusCode.BadRequest, """{"detail":"agent offline"}""") : (HttpStatusCode.OK, $"[{FailingCheck("ping", "Ping")}]")
        };

        var summary = await SummaryAsync(tactical);

        Assert.Equal(TacticalRmmMcpTools.FleetMaxCheckedAgents - 1, summary.GetProperty("checked_agents").GetInt32());
        Assert.Equal(6, summary.GetProperty("unchecked_agents").GetInt32());
        Assert.Contains("narrow", summary.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal(TacticalRmmMcpTools.FleetMaxCheckedAgents, tactical.Requests.Count(r => r.EndsWith("/checks/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_site_takes_precedence_over_a_client_and_stale_days_is_validated() {
        var tactical = new Tactical();

        var summary = await SummaryAsync(tactical, clientId: 3, siteId: 4, checkDetails: false);

        Assert.Equal("site 4", summary.GetProperty("scope").GetString());
        Assert.Contains("/agents/?site=4", tactical.Requests);
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(tactical.Handler);
        await fixture.SignInAsync("knox_tok");
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmFleetSummary(fixture.Factory, fixture.ContextAccessor, fixture.Config, stale_days: 0));
    }

    private sealed class SyncProgress(Action<ProgressNotificationValue> report) : IProgress<ProgressNotificationValue> {
        private readonly Lock _gate = new();

        public void Report(ProgressNotificationValue value) {
            lock (_gate) {
                report(value);
            }
        }
    }
}
