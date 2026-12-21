namespace TacticalRmmMcp.Modules.Proposals;

/// <summary>In-process proposals for a single replica; they are lost on restart.</summary>
internal sealed class MemoryProposalStore(ProposalOptions options, TimeProvider clock) : IProposalStore {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, Proposal>> _tenants = new(StringComparer.Ordinal);

    public Task<bool> CreateAsync(string tenant, Proposal proposal, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(proposal);
        var now = clock.GetUtcNow();
        lock (_gate) {
            var proposals = Tenant(tenant, now);
            if (proposals.Values.Count(p => p.Effective(now).Status == ProposalStatus.Pending) >= options.MaxPending) {
                return Task.FromResult(false);
            }
            proposals[proposal.Id] = proposal;
            return Task.FromResult(true);
        }
    }

    public Task<Proposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var proposals = Tenant(tenant, now);
            var found = proposals.TryGetValue(idOrCode, out var byId) ? byId : proposals.Values.FirstOrDefault(p => p.Code == idOrCode);
            return Task.FromResult(found?.Effective(now));
        }
    }

    public Task<IReadOnlyList<Proposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.GetUtcNow();
        lock (_gate) {
            IReadOnlyList<Proposal> page = [.. Tenant(tenant, now).Values
                .Select(p => p.Effective(now))
                .Where(p => query.Statuses.Contains(p.Status))
                .Where(p => query.Visible is null || query.Visible(p))
                .OrderByDescending(p => p.CreatedAt)
                .Take(query.Limit)];
            return Task.FromResult(page);
        }
    }

    public Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var proposals = Tenant(tenant, now);
            if (!proposals.TryGetValue(id, out var current)) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.NotFound, null));
            }
            if (current.Status == ProposalStatus.Pending && now >= current.ExpiresAt) {
                var expired = current with { Status = ProposalStatus.Expired, DecidedBy = "expiry", DecidedAt = now };
                proposals[id] = expired;
                return Task.FromResult(new ProposalTransition(TransitionOutcome.Expired, expired));
            }
            if (current.Status != from) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.WrongState, current));
            }
            if (expectedHash is not null && !string.Equals(expectedHash, current.ContentHash, StringComparison.Ordinal)) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.HashMismatch, current));
            }
            var next = current with { Status = to, DecidedBy = current.DecidedBy ?? by, DecidedAt = current.DecidedAt ?? now, Detail = detail ?? current.Detail };
            proposals[id] = next;
            return Task.FromResult(new ProposalTransition(TransitionOutcome.Done, next));
        }
    }

    private Dictionary<string, Proposal> Tenant(string tenant, DateTimeOffset now) {
        if (!_tenants.TryGetValue(tenant, out var proposals)) {
            _tenants[tenant] = proposals = new Dictionary<string, Proposal>(StringComparer.Ordinal);
        }
        foreach (var stale in proposals.Values.Where(p => (p.DecidedAt ?? p.ExpiresAt) + ProposalOptions.Retention <= now).Select(p => p.Id).ToList()) {
            proposals.Remove(stale);
        }
        return proposals;
    }
}
