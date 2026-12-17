using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using TacticalRmmMcp.Modules.Mcp;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class DesktopSetupEvaluatorTests {
    [Fact]
    public async Task Evaluate_reports_unauthenticated_without_session() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings {
                Url = "https://api.example.com",
                TokenStorePath = Path.Combine(dir, "tokens.json")
            }
        };

        using var store = new FileTokenStore(
            config,
            DataProtectionProvider.Create("TacticalRmmMcp.Tests"),
            NullLogger<FileTokenStore>.Instance);

        var status = DesktopSetupEvaluator.Evaluate(config, await store.HasValidTokensAsync());

        Assert.False(status.Authenticated);
        Assert.Equal("http://localhost:3000/login", status.LoginUrl);
        Assert.Contains("browser", status.NextStep!, StringComparison.OrdinalIgnoreCase);
        Assert.True(status.ReadyForTools);
    }
}
