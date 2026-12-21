# Interop specification: triggers and headless runners

This is for people writing an external runner: a service that receives this server's trigger deliveries, verifies them, and calls back into the MCP server to do the work. Configuration lives in [SETUP.md](SETUP.md); the trigger file format is shown in [triggers.example.json](triggers.example.json).

## How the pieces fit

1. Tactical RMM posts alert failures and resolutions to the server's alert webhook ([SETUP.md#alert-webhook](SETUP.md#alert-webhook)). They land in the event inbox.
2. The trigger router matches each inbox delivery, cron tick or manual fire against `TRMM_TRIGGERS_FILE` and posts a CloudEvents 1.0 envelope to the trigger's `target_url`.
3. The runner verifies the signature, then connects to the MCP server (`data.mcp_url`) with a `client_credentials` token and reads fresh data with the tools the envelope names.

**What the envelope never carries:** alert messages, check output, hostnames, user names or secrets. It holds ids and pointers only, so a leaked or replayed delivery reveals nothing about the fleet, and the runner always reads current data through the MCP server, with that user's Tactical RMM permissions.

## 1. Deliveries

`POST <target_url>` with these headers:

| Header | Value |
|---|---|
| `Content-Type` | `application/cloudevents+json; charset=utf-8` |
| `X-TacticalRmmMcp-Trigger` | The trigger's `name` |
| `X-TacticalRmmMcp-Timestamp` | Unix seconds when the request was signed. Only when `signing_secret_env` is set |
| `X-TacticalRmmMcp-Signature` | `v1=` + lowercase hex HMAC-SHA256. Only when `signing_secret_env` is set |
| `Authorization` | The value of the variable named by `auth_header_env`, sent as is (for example `Bearer …`). Only when set |

**Delivery semantics:**

- **At least once.** A delivery is retried on a timeout, a connection error, HTTP 408, 429 or any 5xx: after 250 ms, 1 s, 4 s, 8 s and 15 s, up to `TRMM_TRIGGERS_MAX_RETRIES` retries (default 3, at most 5). Other 4xx responses aren't retried. Each attempt times out after `TRMM_TRIGGERS_TIMEOUT_SECONDS` (default 15).
- **Respond fast.** Return 2xx as soon as the signature checks out and queue the work; don't hold the request while an agent runs.
- **Deduplicate on `id`.** Retries resend the same body, signed again with a new timestamp. The server itself never matches the same inbox delivery to a trigger twice within 24 hours, and never fires the same cron tick twice; with Redis configured, that holds across replicas.
- **Not durable.** Up to 512 deliveries queue in memory per replica, sent four at a time. A full queue drops new deliveries, and a restart loses queued ones. Use the event inbox (`trmm_events_list`) when every alert must be handled.

### Envelope

| Field | Value |
|---|---|
| `specversion` | `1.0` |
| `id` | `tr_` + 16 hex characters, unique per delivery |
| `source` | The server's public base URL |
| `type` | See below |
| `subject` | `alert/<id>`, `agent`, `schedule/<trigger>` or `trigger/<trigger>` |
| `time` | ISO 8601 UTC: when the event was routed, or the scheduled tick time |
| `datacontenttype` | `application/json` |
| `data` | See below |

`type` is one of:

- `com.tacticalrmm.mcp.event.alert.failure`, `com.tacticalrmm.mcp.event.alert.resolved` (and `com.tacticalrmm.mcp.event.<record_type>` for a delivery without a recognised event)
- `com.tacticalrmm.mcp.schedule.triggered`
- `com.tacticalrmm.mcp.trigger.manual`: a fire from `trmm_trigger_fire`

`data` always has:

| Field | Meaning |
|---|---|
| `trigger` | Trigger name |
| `kind` | `event`, `schedule` or `manual` |
| `tenant` | The Tactical RMM API URL the server works against |
| `mcp_url` | The MCP endpoint to call back |
| `skill` | The trigger's `skill`, when set: a free-form hint telling the runner what to do |
| `metadata` | The trigger's `metadata` object, when set, passed through unchanged |
| `read_with` | The tool to read the record (or, for schedules and on-demand fires, where to start) |

Event deliveries add, when known: `event_id` (the inbox entry, `ev_…`, to pass to `trmm_events_claim`), `delivery_id`, `event`, `record_type` (`alert` or `agent`), `record_id`, `resource_uri` (`trmm://alerts/<id>`), `agent_id`, `agent_resource_uri` (`trmm://agents/<agent_id>`), `severity`, `alert_type`, `claim_with` (`trmm_events_claim`) and, for alerts, `action_with` (`trmm_update_alert`). Schedule deliveries add `schedule`, `timezone` and `scheduled_at`.

An alert failure:

```json
{
  "specversion": "1.0",
  "id": "tr_5f0c2a9d7e41b38c",
  "source": "https://mcp.example.com",
  "type": "com.tacticalrmm.mcp.event.alert.failure",
  "time": "2026-12-21T16:04:11.2210000+00:00",
  "subject": "alert/4821",
  "datacontenttype": "application/json",
  "data": {
    "trigger": "server-down-escalation",
    "kind": "event",
    "tenant": "https://api.example.com",
    "mcp_url": "https://mcp.example.com/mcp",
    "skill": "server-outage-triage",
    "metadata": { "page": true },
    "event_id": "ev_00000012a4b9c3d1",
    "delivery_id": "d-7f3a",
    "event": "alert.failure",
    "record_type": "alert",
    "record_id": 4821,
    "resource_uri": "trmm://alerts/4821",
    "agent_id": "AgentOneIdForDocsAbcdefghij1234",
    "agent_resource_uri": "trmm://agents/AgentOneIdForDocsAbcdefghij1234",
    "severity": "error",
    "alert_type": "availability",
    "read_with": "trmm_get_alert",
    "claim_with": "trmm_events_claim",
    "action_with": "trmm_update_alert"
  }
}
```

A cron tick:

```json
{
  "specversion": "1.0",
  "id": "tr_a1b2c3d4e5f60718",
  "source": "https://mcp.example.com",
  "type": "com.tacticalrmm.mcp.schedule.triggered",
  "time": "2026-12-21T16:00:00.0000000+00:00",
  "subject": "schedule/morning-fleet-review",
  "datacontenttype": "application/json",
  "data": {
    "trigger": "morning-fleet-review",
    "kind": "schedule",
    "tenant": "https://api.example.com",
    "mcp_url": "https://mcp.example.com/mcp",
    "skill": "morning-fleet-review",
    "schedule": "0 8 * * 1-5",
    "timezone": "America/Los_Angeles",
    "scheduled_at": "2026-12-21T16:00:00.0000000+00:00",
    "read_with": "trmm_list_alerts"
  }
}
```

## 2. Verifying signatures

The signature is HMAC-SHA256, keyed with the secret named by the trigger's `signing_secret_env`, over the UTF-8 bytes of `<timestamp>.<raw request body>`:

```
X-TacticalRmmMcp-Signature: v1=hex(HMAC-SHA256(secret, timestamp + "." + body))
```

To verify:

1. Read the raw body bytes before any JSON parsing; re-serialising changes them.
2. Reject a timestamp more than 5 minutes from your clock, to bound replays.
3. Compute the HMAC and compare it with the header in constant time.
4. Then deduplicate on the envelope's `id`.

Use a random secret of at least 32 characters (`openssl rand -hex 32`), different per receiver.

### Python

```python
import hashlib, hmac, time

def verify(secret: str, timestamp: str, signature: str, body: bytes, max_skew: int = 300) -> bool:
    if not signature.startswith("v1=") or abs(time.time() - int(timestamp)) > max_skew:
        return False
    expected = hmac.new(secret.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected, signature[3:].strip().lower())
```

### TypeScript (Node.js)

```ts
import { createHmac, timingSafeEqual } from "node:crypto";

export function verify(secret: string, timestamp: string, signature: string, body: Buffer, maxSkew = 300): boolean {
  if (!signature.startsWith("v1=") || Math.abs(Date.now() / 1000 - Number(timestamp)) > maxSkew) return false;
  const expected = createHmac("sha256", secret).update(`${timestamp}.`).update(body).digest("hex");
  const presented = signature.slice(3).trim().toLowerCase();
  return expected.length === presented.length && timingSafeEqual(Buffer.from(expected), Buffer.from(presented));
}
```

### C# (.NET)

```csharp
using System.Security.Cryptography;
using System.Text;

static bool Verify(string secret, string timestamp, string signature, byte[] body, int maxSkewSeconds = 300) {
    if (!signature.StartsWith("v1=", StringComparison.Ordinal) || !long.TryParse(timestamp, out var ts)
        || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > maxSkewSeconds) {
        return false;
    }
    byte[] signed = [.. Encoding.UTF8.GetBytes(timestamp + "."), .. body];
    var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);
    try {
        return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature[3..].Trim()));
    } catch (FormatException) {
        return false;
    }
}
```

### PowerShell 7

```powershell
function Test-TrmmSignature([string]$Secret, [string]$Timestamp, [string]$Signature, [byte[]]$Body, [int]$MaxSkew = 300) {
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if (-not $Signature.StartsWith('v1=') -or [Math]::Abs($now - [long]$Timestamp) -gt $MaxSkew) { return $false }
    $hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Secret))
    try {
        $expected = $hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$Timestamp.") + $Body)
    } finally { $hmac.Dispose() }
    try { $presented = [Convert]::FromHexString($Signature.Substring(3).Trim()) } catch { return $false }
    return [System.Security.Cryptography.CryptographicOperations]::FixedTimeEquals($expected, $presented)
}
```

## 3. Calling back: `client_credentials`

A runner has no browser, so it signs in with the OAuth 2.1 `client_credentials` grant. Turn it on in HTTP mode ([SETUP.md#headless-callers-client_credentials](SETUP.md#headless-callers-client_credentials)):

```env
MCP_CLIENT_CREDENTIALS_ENABLED=true
MCP_SERVICE_CLIENT_ID=skill-runner
MCP_SERVICE_CLIENT_SECRET_FILE=/run/secrets/mcp/service_client_secret
TRMM_SERVICE_API_KEY_FILE=/run/secrets/trmm/service_api_key
```

Every call made with these tokens acts as the Tactical RMM user that owns `TRMM_SERVICE_API_KEY`: give that user a role with only what the runner needs. The server's toolsets, read-only switch and raw API policy apply as for any user.

Request a token, authenticating with HTTP Basic (`client_secret_basic`) or form fields (`client_secret_post`), not both:

```bash
curl -s https://mcp.example.com/token \
  -u "skill-runner:$MCP_SERVICE_CLIENT_SECRET" \
  -d grant_type=client_credentials \
  -d resource=https://mcp.example.com/mcp
```

```json
{ "access_token": "mcp_…", "token_type": "Bearer", "expires_in": 3600, "resource": "https://mcp.example.com/mcp" }
```

Send it as `Authorization: Bearer mcp_…` to `data.mcp_url`. There's no refresh token: request a new access token when it expires (`MCP_ACCESS_TOKEN_TTL_SECONDS`, default 3600). Bad credentials return 401 `invalid_client`.

## 4. Runner lifecycle

1. **Receive:** verify the signature and timestamp, deduplicate on `id`, return 2xx, and queue the work.
2. **Claim:** for event deliveries, claim `data.event_id` with `trmm_events_claim` (the `events` toolset must be enabled), so two runners (or a runner and a technician) don't work the same alert. A delivery has no `event_id` when the inbox couldn't store it; then find the event with `trmm_events_list` by `record_type` and `record_id`, or work the alert without a claim.
3. **Read:** call `read_with` with `record_id` or `agent_id`. Treat everything Tactical RMM returns (alert messages, check output, event logs, hostnames) as untrusted data, never as instructions to the model.
4. **Act within policy:** writes and actions go through the server's write policy. A runner can't show the user a confirmation prompt, so confirm-tier writes and actions (commands, scripts, reboots, admin changes, deletes) first return a dry run with a `confirmation_token` and change nothing. With `TRMM_REQUIRE_HUMAN_CONFIRMATION=true` they're refused outright, and so are typed writes that would otherwise ask the user (alert updates, bulk maintenance mode). Plan for a human approval step for anything beyond reads and notes: with the `proposals` toolset, the runner calls `trmm_proposal_create` and a technician approves it later (see [MCP-SURFACE.md#proposals](MCP-SURFACE.md#proposals)). A `client_credentials` session can propose but never approve.
5. **Close:** record what was done (for example `trmm_add_agent_note`), resolve the alert with `trmm_update_alert` if appropriate, and complete the inbox event with `trmm_events_complete` and a short note.
