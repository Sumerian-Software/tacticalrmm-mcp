using System.Net;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class EventLogTests {
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";

    private static string Event(string type, string source, int id, string time, string message) =>
        JsonSerializer.Serialize(new { eventType = type, source, eventID = id, time = time + " +0000 UTC", message, uid = 1 });

    private static readonly string Log = "[" + string.Join(",",
        Event("INFO", "Service Control Manager", 7036, "2026-12-17 20:56:02", "The Network Setup Service service entered the running state."),
        Event("INFO", "Service Control Manager", 7036, "2026-12-17 20:55:13", "The Software Protection service entered the stopped state."),
        Event("INFO", "Service Control Manager", 7036, "2026-12-17 20:54:42", "The Software Protection service entered the stopped state."),
        Event("ERROR", "Service Control Manager", 7031, "2026-12-17 20:17:54", "The TacticalRMM Agent Service service terminated unexpectedly."),
        Event("ERROR", "Service Control Manager", 7031, "2026-12-17 20:13:44", "The TacticalRMM Agent Service service terminated unexpectedly."),
        Event("WARNING", "Microsoft-Windows-Time-Service", 36, "2026-12-17 19:59:30", "The time service has not synchronized the system time."),
        Event("ERROR", "Microsoft-Windows-TPM-WMI", 1796, "2026-12-17 19:59:01", "The Secure Boot update failed\r\n  with error 0x80070002.")) + "]";

    private static async Task<(string Output, List<string> Paths)> Run(
        string log = "System", string level = "warning", string? source = null, int? eventId = null, string? search = null, int limit = 50) {
        var paths = new List<string>();
        var handler = new StubHttpHandler {
            Responder = request => {
                paths.Add(request.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Log, Encoding.UTF8, "application/json") };
            }
        };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        await fixture.SignInAsync("k");
        var output = await TacticalRmmMcpTools.TrmmGetEventLog(fixture.Factory, fixture.ContextAccessor, fixture.Config,
            AgentId, log, 2, level, source, eventId, search, limit);
        return (output, paths);
    }

    [Fact]
    public async Task By_default_only_errors_and_warnings_are_listed_with_repeats_merged() {
        var (output, paths) = await Run(log: "system");

        Assert.Equal([$"/agents/{AgentId}/eventlog/System/2/"], paths);
        Assert.Contains("System log, last 2 days: 7 events (ERROR 3, WARNING 1, INFO 3)", output, StringComparison.Ordinal);
        Assert.Contains("4 events as 3 distinct", output, StringComparison.Ordinal);
        Assert.Contains("2026-12-17 20:17:54 | 2 since 2026-12-17 20:13:44 | ERROR | Service Control Manager | 7031 |", output, StringComparison.Ordinal);
        Assert.Contains("The Secure Boot update failed with error 0x80070002.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Network Setup", output, StringComparison.Ordinal);
        Assert.Contains("Most frequent events not shown: 3x INFO Service Control Manager 7036", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filters_narrow_the_listing() {
        Assert.Contains("1 events as 1 distinct", (await Run(level: "all", eventId: 36)).Output, StringComparison.Ordinal);
        Assert.Contains("1 events as 1 distinct", (await Run(source: "tpm")).Output, StringComparison.Ordinal);
        Assert.Contains("2 events as 1 distinct", (await Run(level: "all", search: "software protection")).Output, StringComparison.Ordinal);
        Assert.Contains("3 events as 2 distinct", (await Run(level: "error")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Limit_keeps_the_newest_lines_and_says_more_exist() {
        var (output, _) = await Run(limit: 1);

        Assert.Contains("showing the newest 1", output, StringComparison.Ordinal);
        Assert.Contains("| 7031 |", output, StringComparison.Ordinal);
        Assert.DoesNotContain("| 1796 |", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Setup", "warning", 1)]
    [InlineData("System", "verbose", 1)]
    [InlineData("System", "warning", 31)]
    public async Task Invalid_arguments_are_rejected(string log, string level, int days) {
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(new StubHttpHandler());
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmGetEventLog(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, log, days, level));
    }
}
