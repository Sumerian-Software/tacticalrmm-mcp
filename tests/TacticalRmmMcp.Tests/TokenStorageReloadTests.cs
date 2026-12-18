using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class TokenStorageReloadTests {
    private static AppConfig MakeConfig(string tokenPath) => new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HttpPort = 3000,
        TacticalRmm = new TacticalRmmSettings {
            Url = "https://api.example.com",
            TokenStorePath = tokenPath
        }
    };

    [Fact]
    public async Task Reloads_session_written_by_another_process() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "tokens.json");
        var dp = DataProtectionProvider.Create("TacticalRmmMcp.Tests");

        try {
            // Process A: empty store at startup.
            using var a = new FileTokenStore(MakeConfig(path), dp, NullLogger<FileTokenStore>.Instance);
            Assert.Null(await a.GetDefaultTokenAsync());

            // Process B: writes a session and persists to disk.
            using (var b = new FileTokenStore(MakeConfig(path), dp, NullLogger<FileTokenStore>.Instance)) {
                var futureExpiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
                await b.CreateSessionAsync("knox_access_xyz", "refresh_xyz", futureExpiry, desktop: true);
            }

            // Wait for FileSystemWatcher debounce + reload.
            UserTokenEntry? observed = null;
            for (var i = 0; i < 50; i++) {
                await Task.Delay(100);
                observed = await a.GetDefaultTokenAsync();
                if (observed is not null) {
                    break;
                }
            }

            Assert.NotNull(observed);
            Assert.Equal("knox_access_xyz", observed!.AccessToken);
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
