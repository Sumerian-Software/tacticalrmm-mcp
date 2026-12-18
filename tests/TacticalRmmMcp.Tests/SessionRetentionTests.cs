using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TacticalRmmMcp.Modules.Authentication.Models;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Modules.Common.Models;
using Xunit;

namespace TacticalRmmMcp.Tests;

[Collection("ProcessState")]
public class SessionRetentionTests {
    private static FileTokenStore CreateStore(string path) {
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            TacticalRmm = new TacticalRmmSettings {
                Url = "https://api.example.com",
                TokenStorePath = path
            }
        };
        return new FileTokenStore(
            config,
            DataProtectionProvider.Create("TacticalRmmMcp.Tests.Retention"),
            NullLogger<FileTokenStore>.Instance);
    }

    [Fact]
    public async Task IsValidSession_true_when_access_expired_but_refresh_token_present() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "tokens.json");

        try {
            using var store = CreateStore(path);
            var expiredAccess = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
            var issued = await store.CreateSessionAsync("access", "refresh", expiredAccess, desktop: true);

            Assert.True(await store.IsValidSessionAsync(issued.AccessToken));
            Assert.True(await store.HasValidTokensAsync());
            Assert.NotNull(await store.GetDefaultTokenAsync());
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PruneExpired_keeps_refresh_capable_sessions() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "tokens.json");

        try {
            using var store = CreateStore(path);
            var expiredAccess = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
            var issued = await store.CreateSessionAsync("access", "refresh", expiredAccess);

            var pruned = await store.PruneExpiredAsync();

            Assert.Equal(0, pruned);
            Assert.True(await store.IsValidSessionAsync(issued.AccessToken));
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PruneExpired_removes_session_without_refresh_token() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "tokens.json");

        try {
            using var store = CreateStore(path);
            var expiredAccess = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
            var issued = await store.CreateSessionAsync("access", null, expiredAccess);

            var pruned = await store.PruneExpiredAsync();

            Assert.Equal(1, pruned);
            Assert.False(await store.IsValidSessionAsync(issued.AccessToken));
            Assert.False(await store.HasValidTokensAsync());
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UpdateSessionTokensAsync_extends_usable_session() {
        var dir = Path.Combine(Path.GetTempPath(), "tacticalrmm-mcp-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "tokens.json");

        try {
            using var store = CreateStore(path);
            var expiredAccess = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
            var issued = await store.CreateSessionAsync("old_access", "refresh", expiredAccess);
            var newExpiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();

            await store.UpdateSessionTokensAsync(issued.SessionId, "new_access", "new_refresh", newExpiry);
            var entry = await store.GetTokenAsync(issued.AccessToken);

            Assert.NotNull(entry);
            Assert.Equal("new_access", entry.AccessToken);
            Assert.Equal("new_refresh", entry.RefreshToken);
            Assert.Equal(newExpiry, entry.ExpiresAt);
            Assert.True(await store.IsValidSessionAsync(issued.AccessToken));
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SessionValidity_false_when_access_and_refresh_missing() {
        var entry = new UserTokenEntry {
            AccessToken = "access",
            RefreshToken = "",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds()
        };

        Assert.False(SessionValidity.IsUsable(entry));
    }
}
