using System.Net;
using System.Text;
using System.Text.Json;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class CompactOutputTests {
    private const string AgentId = "AgentOneIdForTestsAbcdefghij1234";

    private static readonly ApiPolicy Writable = new(new ApiPolicyOptions());

    private static async Task<TacticalRmmTestHelpers.Fixture> Serving(string json) {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
        };
        var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        await fixture.SignInAsync("k");
        return fixture;
    }

    [Fact]
    public async Task Lists_are_compact_json_with_one_record_per_line() {
        await using var fixture = await Serving("""[{"id":1,"name":"Clean temp","category":"Maintenance","shell":"powershell"},{"id":2,"name":"Disk report","category":"Reports","shell":"cmd"}]""");

        var text = await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config);

        Assert.Equal("""
            {"count":2,"scripts":[
            {"id":1,"name":"Clean temp","category":"Maintenance","shell":"powershell"},
            {"id":2,"name":"Disk report","category":"Reports","shell":"cmd"}
            ]}
            """.ReplaceLineEndings("\n"), text.Split("\n\n[cache]")[0]);
    }

    [Fact]
    public async Task Services_default_to_four_columns_and_attention_shows_stopped_automatic_services() {
        await using var fixture = await Serving("""
            [{"name":"Spooler","display_name":"Print Spooler","status":"running","start_type":"Automatic","pid":4,"username":"LocalSystem","description":"Spools print jobs","binpath":"C:\\Windows\\spoolsv.exe"},
             {"name":"wuauserv","display_name":"Windows Update","status":"stopped","start_type":"Automatic (Delayed Start)","pid":0,"username":"LocalSystem","description":"Updates","binpath":"svchost.exe"},
             {"name":"Fax","display_name":"Fax","status":"stopped","start_type":"Manual","pid":0,"username":"NetworkService","description":"Fax","binpath":"fxssvc.exe"}]
            """);

        var all = await TacticalRmmMcpTools.TrmmListAgentServices(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId);
        var attention = await TacticalRmmMcpTools.TrmmListAgentServices(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, attention: true);
        var detail = await TacticalRmmMcpTools.TrmmListAgentServices(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, detail: true);

        Assert.Contains("\"count\":3", all, StringComparison.Ordinal);
        Assert.DoesNotContain("binpath", all, StringComparison.Ordinal);
        Assert.Contains("\"count\":1", attention, StringComparison.Ordinal);
        Assert.Contains("wuauserv", attention, StringComparison.Ordinal);
        Assert.Contains("Spools print jobs", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scripts_filter_by_category_and_detail_adds_descriptions() {
        await using var fixture = await Serving("""[{"id":1,"name":"Clean temp","category":"Maintenance","shell":"powershell","description":"Deletes temp files","args":["-Days 7"]},{"id":2,"name":"Disk report","category":"Reports","shell":"cmd","description":"Lists disks"}]""");

        var maintenance = await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config, category: "maint");
        var detail = await TacticalRmmMcpTools.TrmmListScripts(fixture.Factory, fixture.ContextAccessor, fixture.Config, detail: true);

        Assert.Contains("\"count\":1", maintenance, StringComparison.Ordinal);
        Assert.DoesNotContain("Deletes temp files", maintenance, StringComparison.Ordinal);
        Assert.Contains("Deletes temp files", detail, StringComparison.Ordinal);
        Assert.Contains("-Days 7", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Audit_log_leaves_out_change_values_unless_asked() {
        await using var fixture = await Serving("""{"total":1,"audit_logs":[{"id":9,"entry_time":"2026-12-17T20:00:00Z","username":"tech","action":"modify","object_type":"agent","message":"tech modified agent","after_value":{"description":"web server","monitoring_type":"server"}}]}""");

        var plain = await TacticalRmmMcpTools.TrmmListAuditLogs(fixture.Factory, fixture.ContextAccessor, fixture.Config);
        var changes = await TacticalRmmMcpTools.TrmmListAuditLogs(fixture.Factory, fixture.ContextAccessor, fixture.Config, include_changes: true);

        Assert.Contains("tech modified agent", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("after_value", plain, StringComparison.Ordinal);
        Assert.Contains("\"monitoring_type\":\"server\"", changes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_history_previews_long_commands_and_output_unless_full() {
        var output = string.Join("\n", Enumerable.Range(1, 100).Select(i => $"line {i}"));
        await using var fixture = await Serving(JsonSerializer.Serialize(new {
            count = 1,
            results = new[] {
                new { id = 1, time = "2026-12-17T20:00:00Z", type = "cmd_run", username = "tech", command = "Get-Service", results = output,
                      script_results = new { stdout = output, stderr = "", retcode = 0 }, collector_all_output = false }
            }
        }));

        var preview = await TacticalRmmMcpTools.TrmmGetAgentHistory(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId);
        var full = await TacticalRmmMcpTools.TrmmGetAgentHistory(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, full: true);

        Assert.Contains("line 1 line 2", preview, StringComparison.Ordinal);
        Assert.Contains("… (full=true for all)", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("line 100", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("collector_all_output", preview, StringComparison.Ordinal);
        Assert.Contains("line 100", full, StringComparison.Ordinal);
    }

    private sealed class HangingHandler : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_request_past_its_timeout_reports_how_long_it_waited() {
        using var http = new HttpClient(new HangingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new TacticalRmmClient(new TacticalRmmSettings { Url = TacticalRmmTestHelpers.ApiUrl }, http, "knox:t") {
            RequestTimeout = TimeSpan.FromMilliseconds(100)
        };

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync<JsonElement>("/agents/"));

        var timeout = Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal("Tactical RMM didn't answer within 0 s. Try again, or a narrower request or a smaller page.", timeout.Message);
    }

    [Fact]
    public void Requests_wait_60_seconds_unless_a_tool_raises_it() =>
        Assert.Equal(TimeSpan.FromSeconds(60), TacticalRmmClient.DefaultRequestTimeout);

    [Theory]
    [InlineData(185, null, true)]
    [InlineData(186, null, false)]
    [InlineData(4, null, false)]
    [InlineData(100, 100, false)]
    [InlineData(85, 100, true)]
    public async Task Run_command_accepts_waits_that_fit_in_one_tool_call(int timeout, int? callSeconds, bool accepted) {
        await using var fixture = await Serving("""{"agent_id":"AgentOneIdForTestsAbcdefghij1234","hostname":"web-01"}""");
        var limits = callSeconds is { } s ? new McpToolLimits { CallTimeout = TimeSpan.FromSeconds(s) } : null;

        var run = () => TacticalRmmMcpTools.TrmmRunCommand(fixture.Factory, fixture.ContextAccessor, fixture.Config, Writable,
            AgentId, "whoami", "cmd", timeout: timeout, limits: limits);

        if (accepted) {
            Assert.Contains("dry_run", await run(), StringComparison.Ordinal);
        } else {
            var ex = await Assert.ThrowsAsync<ToolInputException>(run);
            Assert.Contains("MCP_TOOL_TIMEOUT_SECONDS", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Processes_show_the_top_ones_with_machine_totals() {
        await using var fixture = await Serving("""
            [{"name":"sqlservr.exe","pid":10,"membytes":2147483648,"username":"NT SERVICE\\MSSQLSERVER","id":0,"cpu_percent":"12.5"},
             {"name":"chrome.exe","pid":20,"membytes":524288000,"username":"CORP\\amy","id":1,"cpu_percent":"30.0"},
             {"name":"svchost.exe","pid":30,"membytes":10485760,"username":"NT AUTHORITY\\SYSTEM","id":2,"cpu_percent":"0.0"}]
            """);

        var byMemory = await TacticalRmmMcpTools.TrmmListAgentProcesses(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, limit: 1);
        var byCpu = await TacticalRmmMcpTools.TrmmListAgentProcesses(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, "cpu", limit: 1);
        var search = await TacticalRmmMcpTools.TrmmListAgentProcesses(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, search: "amy");

        Assert.Contains("\"processes_running\":3,\"memory_used_mb\":2558,\"cpu_percent_total\":42.5", byMemory, StringComparison.Ordinal);
        Assert.Contains("{\"name\":\"sqlservr.exe\",\"pid\":10,\"memory_mb\":2048,\"cpu_percent\":12.5", byMemory, StringComparison.Ordinal);
        Assert.Contains("\"more_available\":true", byMemory, StringComparison.Ordinal);
        Assert.Contains("chrome.exe", byCpu, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlservr.exe", byCpu.Split("processes\":")[1], StringComparison.Ordinal);
        Assert.Contains("\"count\":1", search, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ToolInputException>(() =>
            TacticalRmmMcpTools.TrmmListAgentProcesses(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, "disk"));
    }

    [Fact]
    public async Task Software_and_updates_leave_out_long_text_unless_detail() {
        await using var fixture = await Serving("""
            {"software":[{"name":"7-Zip","version":"24.08","publisher":"Igor Pavlov","install_date":"2026-01-02","size":"5 MB","uninstall":"\"C:\\Program Files\\7-Zip\\Uninstall.exe\""}],
             "winupdates":[{"id":1,"kb":"KB1","title":"Update","installed":false,"description":"Install this update to resolve issues in Windows."}]}
            """);

        var software = await TacticalRmmMcpTools.TrmmListAgentSoftware(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId);
        var softwareDetail = await TacticalRmmMcpTools.TrmmListAgentSoftware(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, detail: true);
        var updates = await TacticalRmmMcpTools.TrmmListAgentUpdates(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId);
        var updatesDetail = await TacticalRmmMcpTools.TrmmListAgentUpdates(fixture.Factory, fixture.ContextAccessor, fixture.Config, AgentId, detail: true);

        Assert.Contains("7-Zip", software, StringComparison.Ordinal);
        Assert.DoesNotContain("Uninstall.exe", software, StringComparison.Ordinal);
        Assert.Contains("Uninstall.exe", softwareDetail, StringComparison.Ordinal);
        Assert.Contains("KB1", updates, StringComparison.Ordinal);
        Assert.DoesNotContain("resolve issues", updates, StringComparison.Ordinal);
        Assert.Contains("resolve issues", updatesDetail, StringComparison.Ordinal);
    }
}
