using System.Net;
using TacticalRmmMcp.Modules.TacticalRmm.Services;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class TacticalRmmResponseSanitizerTests {
    [Fact]
    public void SafeFailureMessage_omits_upstream_body() {
        var msg = TacticalRmmResponseSanitizer.SafeFailureMessage("API GET /api/Tickets", HttpStatusCode.BadRequest);
        Assert.Equal("API GET /api/Tickets failed (400).", msg);
        Assert.DoesNotContain("administrator", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqlLogFingerprint_is_stable_and_short() {
        var a = TacticalRmmResponseSanitizer.SqlLogFingerprint("SELECT 1");
        var b = TacticalRmmResponseSanitizer.SqlLogFingerprint("SELECT 1");
        var c = TacticalRmmResponseSanitizer.SqlLogFingerprint("SELECT 2");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Equal(12, a.Length);
    }
}
