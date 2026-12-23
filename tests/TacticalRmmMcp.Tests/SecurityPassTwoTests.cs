using Microsoft.AspNetCore.Http;
using TacticalRmmMcp.Modules.Authentication.Endpoints;
using TacticalRmmMcp.Modules.Authentication.Services;
using TacticalRmmMcp.Tests.TestDoubles;
using Xunit;

namespace TacticalRmmMcp.Tests;

public class SecurityPassTwoTests {
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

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
}
