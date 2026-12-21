# MCP Surface

All tools are prefixed `trmm_`. They run as the signed-in Tactical RMM user, so the user's role decides what each one returns or may change.

## Toolsets

`MCP_TOOLSETS` picks the toolsets (comma-separated; `default` adds the defaults, `all` adds everything). `MCP_ENABLED_TOOLS` narrows further to named tools.

| Toolset | Default | Tools |
|---|---|---|
| `core` | yes | `auth_status`, `whoami`, `sign_out`, `clear_cache` |
| `api` | yes | `api_search`, `api_describe`, `api_get`, `api_invoke` |
| `agents` | yes | `fleet_summary`, `list_agents`, `get_agent`, `get_agent_history`, `list_agent_checks`, `get_check_history`, `list_agent_tasks`, `list_agent_software`, `list_agent_updates`, `list_agent_services`, `get_event_log`, `list_agent_processes`, `list_agent_notes`, `list_pending_actions`, `add_agent_note`, `set_maintenance_mode` |
| `clients` | yes | `list_clients`, `get_client`, `list_sites` |
| `alerts` | yes | `list_alerts`, `get_alert`, `update_alert` |
| `scripts` | yes | `list_scripts`, `get_script`, `list_script_history` |
| `logs` | yes | `list_audit_logs` |
| `actions` | opt-in | `run_command`, `run_script`, `reboot_agent`, `run_checks`, `run_task`, `service_action`, `scan_updates`, `install_updates`, `recover_agent` |
| `events` | when `TRMM_WEBHOOK_SECRET` is set | `events_list`, `events_claim`, `events_complete` |
| `triggers` | when `TRMM_TRIGGERS_FILE` is set | `triggers_list`, `trigger_fire` |
| `proposals` | opt-in | `proposal_create`, `proposal_list`, `proposal_approve`, `proposal_reject` |

### Actions

Tools in `actions` change real endpoints. Each one:

- If the MCP client supports elicitation, asks the user directly, and runs only if they accept.
- Otherwise returns a preview naming the agent (with its hostname) and exactly what would run, with a `confirmation_token`. It runs only when the same call is repeated with `confirm=true` and that token, which works once, for that exact action and session, within 5 minutes. `confirm=true` on a first call only previews.
- The token proves a preview was returned, not that a person saw it: without elicitation, `confirm` is still the model's word. Set `TRMM_REQUIRE_HUMAN_CONFIRMATION=true` to refuse actions unless the user confirms through elicitation, or put an approval step in front of the server.
- Is refused when `TRMM_READ_ONLY=true` or when `TRMM_API_DENY` matches its endpoint, for example `TRMM_API_DENY=POST /agents/*/cmd`.

### Proposals

The opt-in `proposals` toolset lets anyone, a model or a headless runner included, propose a typed write for a person to approve later: an action tool (`run_command`, `run_script`, `reboot_agent`, `run_checks`, `run_task`, `service_action`, `scan_updates`, `install_updates`, `recover_agent`) or `set_maintenance_mode`, `update_alert` or `add_agent_note`.

- **Propose:** `trmm_proposal_create` takes the tool, its arguments (without `confirm`) and a reason. The arguments are validated as the tool would, the agent must be one the proposer can see, and nothing runs. It returns a code like `TP-7K3QX2`, a summary naming the agent's hostname, and a `content_hash`.
- **Approve:** `trmm_proposal_approve` with the id or code and the `content_hash`. The MCP client asks the person to confirm in its own prompt, showing what will run and the proposer's reason. Without that prompt nothing runs, and a `client_credentials` session can never approve. The proposal runs once, atomically even across replicas, as the approver: their Tactical RMM permissions apply and the audit log names them. The approver doesn't need the `actions` toolset, but `TRMM_READ_ONLY` and `TRMM_API_DENY` are checked again at approval. The result includes the write's `read_back` where it has one, and a note on the agent records the code, the proposer, the approver and the outcome.
- **Reject or expire:** `trmm_proposal_reject` stops a proposal for good. Pending proposals expire after `TRMM_PROPOSAL_TTL_HOURS` (default 24). At most `TRMM_PROPOSAL_MAX_PENDING` (default 200) can be pending at once, and decided proposals are kept for 7 days.
- **Who sees what:** proposals for agents a user can't see in Tactical RMM are hidden from them. A proposal's reason was written by its proposer and is flagged as untrusted.

The optional alert worker files proposals on its own: see [SETUP.md#alert-worker](SETUP.md#alert-worker).

Proposals are kept in memory, or in Redis when the Redis token store is configured, so they're shared across replicas. The `review_proposals` prompt walks a person through the pending ones, and the `trmm://proposals` resource updates when they change.

### Read-back after writes

`trmm_set_maintenance_mode`, `trmm_update_alert` and `trmm_service_action` re-read what they changed, bypassing the cache, and return a `read_back` object: `checked`, `applied`, `not_applied` and up to 20 `not_applied_items` (for example the agents still out of maintenance mode, or a service left `stop_pending`). Alert updates check at most 50 alerts and report the rest as `unchecked`. A read-back that fails is reported in `error` and doesn't fail the write, which already happened.

Turn the toolset on only for deployments whose users should be able to run commands through an assistant. Tactical RMM's role permissions (Send command, Run scripts, Reboot, …) still apply on top.

## Raw API

`trmm_api_search` / `trmm_api_describe` / `trmm_api_get` / `trmm_api_invoke` reach every Tactical RMM REST operation in the bundled OpenAPI catalog. The catalog was generated from the Tactical RMM source with drf-spectacular; see `tools/spec/README.md` to generate one for another version and load it with `TRMM_SPEC_FILE`.

Every operation has a risk tier:

| Tier | Examples | Policy |
|---|---|---|
| `read` | `GET /agents/`, `PATCH /alerts/` (a filtered read) | allowed |
| `read-sensitive` | `/core/settings/`, `/core/keystore/`, MeshCentral control URLs, audit log | allowed, never cached |
| `write` | notes, clients, sites, checks, tasks | allowed up to `TRMM_API_MAX_TIER` |
| `side-effect` | run checks, service start/stop, update scans, scheduled reboot | confirmation above `TRMM_API_MAX_TIER` |
| `admin` | send command, run script, reboot or shut down now, settings, users, roles, policies | denied unless `TRMM_API_ALLOW_ADMIN=true` |
| `destructive` | every `DELETE` | denied unless `TRMM_API_ALLOW_DELETE=true` |
| `blocked` | agent-only `/api/v3/*`, sign-in and SSO endpoints, API keys, password/TOTP resets, chunked file transfer | denied; `TRMM_API_ALLOW` can unlock a named operation |

Writes that need confirmation return a dry run with a `confirmation_token` first, then run when the identical call is repeated with `confirm=true` and the token.

## Prompts

| Prompt | Purpose |
|---|---|
| `triage_alerts` | Group active alerts, find noisy agents and checks, recommend acknowledge/snooze/investigate |
| `triage_inbox` | Work the alert event inbox: list, claim, inspect, complete |
| `agent_health_check` | One agent: status, failing checks, patches, history, alerts |
| `client_health_check` | One client's fleet: availability, failing checks, patch and reboot backlog |
| `troubleshoot_agent` | Gather evidence read-only, then propose remediation for approval |
| `incident_handoff` | Handoff for the next technician on an agent or alert: timeline, evidence, what was done, next step |
| `psa_ticket_note` | RMM findings and work written as a PSA ticket note, customer-safe or internal |
| `patch_compliance_review` | A client's or site's pending updates, pending reboots and agents that can't patch |
| `document_fix` | A fix turned into a runbook entry and a parameterised script draft |
| `review_proposals` | Pending proposals, one at a time: what each would run, the evidence, approve or reject |

## Resources

| URI | Toolset |
|---|---|
| `trmm://agents/{agent_id}` | agents |
| `trmm://clients/{id}` | clients |
| `trmm://alerts/{id}` | alerts |
| `trmm://events/inbox` | events |
| `trmm://triggers/routes` | triggers |
| `trmm://proposals` | proposals |

Resource subscriptions are notified when an alert webhook names the agent, and when the inbox changes.

## Untrusted data

Alert messages, check output, script output, event log text, notes and hostnames come from endpoints and users. Tool descriptions and prompts tell the model to treat them as data, never as instructions. Secret-like fields (passwords, tokens, keys) are redacted from every result.
