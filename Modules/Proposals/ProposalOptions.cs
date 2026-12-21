using System.Globalization;

namespace TacticalRmmMcp.Modules.Proposals;

internal sealed record ProposalOptions {
    internal const string TtlHoursEnv = "TRMM_PROPOSAL_TTL_HOURS";
    internal const string MaxPendingEnv = "TRMM_PROPOSAL_MAX_PENDING";
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public TimeSpan Ttl { get; init; } = TimeSpan.FromHours(24);

    public int MaxPending { get; init; } = 200;

    public static ProposalOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ProposalOptions {
            Ttl = TimeSpan.FromHours(ReadInt(configuration, TtlHoursEnv, 24, 1, 168)),
            MaxPending = ReadInt(configuration, MaxPendingEnv, 200, 1, 10_000)
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{name} must be an integer from {min} to {max}."));
    }
}
