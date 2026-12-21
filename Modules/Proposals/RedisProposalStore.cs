using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace TacticalRmmMcp.Modules.Proposals;

/// <summary>
/// Proposals shared by replicas. Per tenant: each proposal as JSON, a code index, a sorted set of every proposal by creation
/// time and one of pending proposals by expiry. Creation and transitions are Lua scripts, so a proposal can't run twice.
/// </summary>
internal sealed class RedisProposalStore(IConnectionMultiplexer redis, ProposalOptions options, TimeProvider clock) : IProposalStore {
    internal const string KeyPrefix = "tacticalrmm:proposals:";
    private const int PageSize = 200;

    private const string CreateScript = """
        if redis.call('ZCOUNT', KEYS[4], ARGV[1], '+inf') >= tonumber(ARGV[2]) then return 0 end
        redis.call('SET', KEYS[1], ARGV[3], 'PX', ARGV[5])
        redis.call('SET', KEYS[2], ARGV[6], 'PX', ARGV[5])
        redis.call('ZADD', KEYS[3], ARGV[1], ARGV[6])
        redis.call('ZADD', KEYS[4], ARGV[4], ARGV[6])
        redis.call('ZREMRANGEBYSCORE', KEYS[3], '-inf', '(' .. ARGV[7])
        redis.call('ZREMRANGEBYSCORE', KEYS[4], '-inf', '(' .. ARGV[7])
        return 1
        """;

    private const string TransitionScript = """
        local raw = redis.call('GET', KEYS[1])
        if not raw then return {'missing', ''} end
        local p = cjson.decode(raw)
        local expires = redis.call('ZSCORE', KEYS[2], ARGV[8])
        if p.status == 'pending' and expires and tonumber(ARGV[6]) >= tonumber(expires) then
          p.status = 'expired'
          p.decided_by = 'expiry'
          p.decided_at = ARGV[7]
          raw = cjson.encode(p)
          redis.call('SET', KEYS[1], raw, 'PX', ARGV[9])
          redis.call('ZREM', KEYS[2], ARGV[8])
          return {'expired', raw}
        end
        if p.status ~= ARGV[1] then return {'state', raw} end
        if ARGV[5] ~= '' and p.content_hash ~= ARGV[5] then return {'hash', raw} end
        p.status = ARGV[2]
        if p.decided_by == nil then
          p.decided_by = ARGV[3]
          p.decided_at = ARGV[7]
        end
        if ARGV[4] ~= '' then p.detail = ARGV[4] end
        raw = cjson.encode(p)
        redis.call('SET', KEYS[1], raw, 'PX', ARGV[9])
        if ARGV[1] == 'pending' then redis.call('ZREM', KEYS[2], ARGV[8]) end
        return {'ok', raw}
        """;

    public async Task<bool> CreateAsync(string tenant, Proposal proposal, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(proposal);
        var keys = new TenantKeys(tenant);
        var now = clock.GetUtcNow();
        var lifetime = proposal.ExpiresAt - now + ProposalOptions.Retention;
        var created = (long)await redis.GetDatabase().ScriptEvaluateAsync(CreateScript,
                [keys.Proposal(proposal.Id), keys.Code(proposal.Code), keys.All, keys.Pending],
                [
                    now.ToUnixTimeMilliseconds(),
                    options.MaxPending,
                    JsonSerializer.Serialize(proposal, ProposalJson.Options),
                    proposal.ExpiresAt.ToUnixTimeMilliseconds(),
                    (long)lifetime.TotalMilliseconds,
                    proposal.Id,
                    (now - options.Ttl - ProposalOptions.Retention).ToUnixTimeMilliseconds()
                ])
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        return created == 1;
    }

    public async Task<Proposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken) {
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var id = idOrCode;
        if (ProposalIds.IsCode(idOrCode)) {
            var mapped = await db.StringGetAsync(keys.Code(idOrCode)).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (mapped.IsNullOrEmpty) {
                return null;
            }
            id = mapped.ToString();
        }
        var raw = await db.StringGetAsync(keys.Proposal(id)).WaitAsync(cancellationToken).ConfigureAwait(false);
        return raw.IsNullOrEmpty ? null : Parse(raw.ToString()).Effective(clock.GetUtcNow());
    }

    public async Task<IReadOnlyList<Proposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var now = clock.GetUtcNow();
        var page = new List<Proposal>();
        for (long start = 0; page.Count < query.Limit; start += PageSize) {
            var ids = await db.SortedSetRangeByRankAsync(keys.All, start, start + PageSize - 1, Order.Descending)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (ids.Length == 0) {
                break;
            }
            var values = await db.StringGetAsync([.. ids.Select(id => keys.Proposal(id.ToString()))]).WaitAsync(cancellationToken).ConfigureAwait(false);
            page.AddRange(values
                .Where(v => !v.IsNullOrEmpty)
                .Select(v => Parse(v.ToString()).Effective(now))
                .Where(p => query.Statuses.Contains(p.Status))
                .Where(p => query.Visible is null || query.Visible(p)));
        }
        return [.. page.Take(query.Limit)];
    }

    public async Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken) {
        var keys = new TenantKeys(tenant);
        var now = clock.GetUtcNow();
        var result = (RedisResult[])(await redis.GetDatabase().ScriptEvaluateAsync(TransitionScript,
                [keys.Proposal(id), keys.Pending],
                [
                    Name(from), Name(to), by, detail ?? "", expectedHash ?? "",
                    now.ToUnixTimeMilliseconds(), now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), id,
                    (long)ProposalOptions.Retention.TotalMilliseconds
                ])
            .WaitAsync(cancellationToken).ConfigureAwait(false))!;
        var outcome = (string)result[0]!;
        var proposal = outcome == "missing" ? null : Parse((string)result[1]!);
        return new ProposalTransition(outcome switch {
            "ok" => TransitionOutcome.Done,
            "expired" => TransitionOutcome.Expired,
            "state" => TransitionOutcome.WrongState,
            "hash" => TransitionOutcome.HashMismatch,
            _ => TransitionOutcome.NotFound
        }, proposal);
    }

    private static Proposal Parse(string json) =>
        JsonSerializer.Deserialize<Proposal>(json, ProposalJson.Options) ?? throw new JsonException("empty proposal");

    private static string Name(ProposalStatus status) => JsonSerializer.Serialize(status).Trim('"');

    private sealed class TenantKeys(string tenant) {
        private readonly string _root = KeyPrefix + "{" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tenant)))[..32] + "}:";

        public RedisKey All => _root + "all";
        public RedisKey Pending => _root + "pending";
        public RedisKey Proposal(string id) => _root + "p:" + id;
        public RedisKey Code(string code) => _root + "c:" + code;
    }
}
