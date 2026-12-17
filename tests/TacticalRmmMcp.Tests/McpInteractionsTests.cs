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
        var outcome = await McpInteractions.TryConfirmAsync(server: null, "Confirm?", CancellationToken.None);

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
}
