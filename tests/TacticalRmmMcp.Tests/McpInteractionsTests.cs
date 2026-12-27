using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TacticalRmmMcp.Modules.TacticalRmm.RawApi;

public sealed class McpInteractionsTests {
    [Fact]
    public void ReportProgress_handles_null_and_emits_values() {
        McpInteractions.ReportProgress(null, 1, 2, "ignored");

        var events = new List<ProgressNotificationValue>();
        var reporter = new SynchronousProgress(events.Add);
        McpInteractions.ReportProgress(reporter, 2, 5, "Step 2");

        var reported = Assert.Single(events);
        Assert.Equal(2, reported.Progress);
        Assert.Equal(5, reported.Total);
        Assert.Equal("Step 2", reported.Message);
    }

    [Fact]
    public void TryExtractPendingConfirmation_parses_dry_run_envelope_and_ignores_other_json() {
        var dryRun = """{"operation":"POST /Actions","tier":"side-effect","reason":"sends email","confirmation_token":"tok_abc123"}""";

        Assert.True(McpInteractions.TryExtractPendingConfirmation(dryRun, out var token, out var summary));
        Assert.Equal("tok_abc123", token);
        Assert.Contains("POST /Actions", summary, StringComparison.Ordinal);
        Assert.Contains("side-effect", summary, StringComparison.Ordinal);
        Assert.Contains("sends email", summary, StringComparison.Ordinal);

        Assert.False(McpInteractions.TryExtractPendingConfirmation("""{"success":true}""", out _, out _));
        Assert.False(McpInteractions.TryExtractPendingConfirmation("not json", out _, out _));
    }

    [Fact]
    public async Task TryConfirmAsync_returns_unsupported_without_server() {
        var outcome = await McpInteractions.TryConfirmAsync(context: null, "Confirm?", () => "", CancellationToken.None);

        Assert.Equal(ElicitationOutcome.Unsupported, outcome);
    }

    [Fact]
    public async Task Whoami_probe_permissions_reports_progress_steps() {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler, apiKey: "service-key");
        var tempDir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-whoami-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            var appConfig = new AppConfig {
                AuthBaseUrl = "http://localhost:3000",
                PublicBaseUrl = "http://localhost:3000",
                TacticalRmm = new TacticalRmmSettings {
                    Url = "https://api.example.com",
                    TokenStorePath = Path.Combine(tempDir, "tokens.json")
                }
            };
            var tokenStore = new FileTokenStore(appConfig, DataProtectionProvider.Create("TacticalRmmMcp.Tests"), NullLogger<FileTokenStore>.Instance);
            await tokenStore.CreateSessionAsync("opaque-token", "refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());

            var events = new List<ProgressNotificationValue>();
            var result = await TacticalRmmMcpTools.TrmmWhoami(
                appConfig,
                httpContextAccessor: null,
                tokenStore,
                fixture.Factory,
                probe_permissions: true,
                progress: new SynchronousProgress(events.Add),
                cancellationToken: CancellationToken.None);

            Assert.Contains("permissions", result, StringComparison.Ordinal);
            Assert.True(events.Count >= 3);
            Assert.Equal(0, events[0].Progress);
            Assert.Equal(events[^1].Total, events.Max(e => e.Progress));
            Assert.Contains("\"allowed\"", result, StringComparison.Ordinal);
        } finally {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class SynchronousProgress(Action<ProgressNotificationValue> onReport) : IProgress<ProgressNotificationValue> {
        public void Report(ProgressNotificationValue value) => onReport(value);
    }

    [Theory]
    [InlineData("2025-06-18", "throw", false)]
    [InlineData("2025-06-18", "cancel", false)]
    [InlineData("2025-06-18", "accept", true)]
    [InlineData("2026-07-28", "throw", false)]
    [InlineData("2026-07-28", "cancel", false)]
    [InlineData("2026-07-28", "accept", true)]
    public async Task A_bulk_write_runs_only_when_the_client_prompt_is_accepted(string protocol, string answer, bool runs) {
        var writes = 0;
        var handler = new StubHttpHandler {
            Responder = r => {
                if (r.Method != HttpMethod.Get) {
                    Interlocked.Increment(ref writes);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            }
        };
        await using var fixture = await TacticalRmmTestHelpers.Fixture.CreateAsync(handler);
        await fixture.SignInAsync("k");
        var tokens = new ApiConfirmationTokens(
            DataProtectionProvider.Create("TacticalRmmMcp.Tests"), new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
        var tool = McpServerTool.Create(
            async (RequestContext<CallToolRequestParams> context, CancellationToken ct) => await TacticalRmmMcpTools.TrmmSetMaintenanceMode(
                fixture.Factory, fixture.ContextAccessor, fixture.Config, new ApiPolicy(new ApiPolicyOptions()), true,
                client_id: 3, tokens: tokens, context: context, cancellationToken: ct),
            new McpServerToolCreateOptions { Name = "maintenance" });
        var toServer = new Pipe();
        var toClient = new Pipe();
        await using var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new McpServerOptions { ToolCollection = [tool] });
        _ = server.RunAsync();
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
            new McpClientOptions {
                ProtocolVersion = protocol,
                Capabilities = new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new() } },
                Handlers = new McpClientHandlers {
                    ElicitationHandler = (_, _) => answer switch {
                        "throw" => throw new InvalidOperationException("dialog closed"),
                        "cancel" => ValueTask.FromResult(new ElicitResult { Action = "cancel" }),
                        _ => ValueTask.FromResult(new ElicitResult { Action = "accept" })
                    }
                }
            });

        try {
            await client.CallToolAsync("maintenance").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        } catch (InvalidOperationException) when (answer == "throw" && protocol == "2026-07-28") {
        }

        Assert.Equal(runs, writes > 0);
    }

    [Fact]
    public void A_body_too_long_to_show_in_full_does_not_fit_the_prompt() {
        Assert.True(McpInteractions.FitsPrompt("""{"body":{"cmd":"whoami"}}"""));
        Assert.False(McpInteractions.FitsPrompt("""{"body":{"cmd":"whoami"},"truncated":"cut"}"""));
        Assert.False(McpInteractions.FitsPrompt(JsonSerializer.Serialize(new { body = new string('x', McpInteractions.MaxPromptBodyChars + 1) })));
    }
}
