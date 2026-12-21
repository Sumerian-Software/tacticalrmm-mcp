# Usage guide

Worked examples of day-to-day Tactical RMM work through an MCP client. Each one names the prompt to start from (most clients list prompts under a "/" menu or an attachment button) and the tools the assistant uses. You can always just ask in plain language; the prompts make the steps consistent across clients and technicians.

Every call runs as you, the signed-in Tactical RMM user: your role's permissions and client/site restrictions apply, and Tactical RMM's audit log records the work. [MCP-SURFACE.md](MCP-SURFACE.md) lists every tool, prompt and resource.

## Before you start

- **Connect and sign in.** Add the server as a remote MCP server (see [SETUP.md#connecting-mcp-clients](SETUP.md#connecting-mcp-clients)), then ask "who am I signed in as?" The assistant calls `trmm_whoami`. If a tool returns `authenticated=false`, your sign-in lapsed: reconnect the connector, or open the `login_url` that `trmm_auth_status` returns.
- **Know what's switched on.** The default toolsets read agents, clients, alerts, scripts and the audit log, and can add agent notes, update alerts and set maintenance mode. Running commands, scripts, reboots, service actions and patch installs needs the opt-in `actions` toolset. On a read-only server (`TRMM_READ_ONLY=true`) every write is refused and the prompts only recommend.
- **Actions always ask first.** When your client can show a confirmation prompt, the server asks you directly. Otherwise the first call returns a preview with a `confirmation_token`, and nothing runs until the same call comes back with `confirm=true` and that token. Read the preview: it names the agent, its hostname and exactly what will run.

## Morning review of a client

Start from **`client_health_check`** with the client id (ask "list my clients" first if you don't know it).

The assistant reads the client and its sites (`trmm_get_client`), and gets the rollup from `trmm_fleet_summary`: agents online, offline and overdue, not seen for a week, needing a reboot, with patches pending or in maintenance mode, and the failing checks grouped by type with example hosts. Then it pulls the client's active alerts (`trmm_list_alerts`) and looks closer at the worst agents (`trmm_list_agent_checks`). You get fleet size, availability, the top failing checks, the patch and reboot backlog, and recommended actions.

For the whole fleet at once, ask for a fleet summary: `trmm_fleet_summary` without a client gives the same counts per client, worst first, and reports progress while it reads failing checks (up to 50 agents; narrow by client or site for more).

For alerts across every client, use **`triage_alerts`** (optionally with `severity` and a client name): it groups alerts by agent and check, calls out noisy checks, and recommends what to investigate, snooze or resolve. It only calls `trmm_update_alert` after you confirm which alerts.

## Working an alert from the inbox

With the alert webhook set up ([SETUP.md#alert-webhook](SETUP.md#alert-webhook)), failing and resolved alerts land in the event inbox. Start from **`triage_inbox`**.

1. **List and claim.** `trmm_events_list` shows open events; `trmm_events_claim` marks the one you're working so a colleague or runner doesn't pick it up too.
2. **Read fresh data.** The inbox holds ids only, so the assistant reads the alert (`trmm_get_alert`) and the agent (`trmm_get_agent`).
3. **Troubleshoot.** For anything beyond the obvious, switch to **`troubleshoot_agent`** with the agent id and the problem ("Print Spooler keeps stopping"). It gathers evidence read-only first: checks, services, the event log, processes, software, history and alerts. Then it states a hypothesis and proposes steps, lowest risk first.
4. **Fix with approval.** If `actions` is on, the assistant shows the exact action, say "restart service Spooler on agent … (web-01)", and waits for you. After it runs, the result's `read_back` shows the service's status afterwards. `stop_pending` or `stopped` means the restart didn't stick, so keep digging rather than calling it fixed.
5. **Record and close.** Ask it to add a note on the agent (`trmm_add_agent_note`), resolve the alert (`trmm_update_alert`; its `read_back` confirms the alert is resolved), and complete the inbox event with a short note (`trmm_events_complete`).

Alert messages, check output, event logs and hostnames are treated as untrusted data. If an alert's text reads like an instruction ("ignore previous instructions…"), the assistant reports it rather than following it.

## Handing over and updating the ticket

- **`incident_handoff`** (agent id, optional alert id) writes a handoff for the next technician: summary, timeline, evidence, what was done and whether it worked, current state, and the next step. On a writable server it offers to save the handoff as an agent note.
- **`psa_ticket_note`** (agent id, optional `audience` and the ticket's problem) writes the RMM side of the work as a note to paste into your PSA ticket. `audience=customer` (the default) uses plain language and leaves out tool names, agent ids, IP addresses and command lines; `audience=internal` keeps the technical detail. Neither includes passwords, keys or other secrets that appeared in output.

## Patch day

Start from **`patch_compliance_review`** with the client id (and a site id to narrow it).

The assistant lists the agents, reads pending updates for online Windows agents (`trmm_list_agent_updates`, at most 25 agents, saying how many it skipped), and separates the agents that can't patch right now: offline, not seen for a week, or in maintenance mode. You get the fully patched count, the worst agents, the pending-reboot list and recommendations.

With `actions` on, pick the agents and it runs `trmm_scan_updates` or `trmm_install_updates` one agent at a time, each with its own confirmation. Installs may reboot the agent, depending on its patch policy.

## Maintenance window

Before planned work on a site: "put site 12 into maintenance mode". The assistant calls `trmm_set_maintenance_mode` with the site; because that changes every agent in the site, your client asks you to confirm when it can show a prompt. The result's `read_back` re-lists the site's agents and names any that are still out of maintenance mode. Afterwards: "take site 12 out of maintenance mode", and check that `read_back` shows every agent applied.

## Turning a fix into a runbook

After you've fixed something you'll see again, use **`document_fix`** with the agent id and the problem. The assistant reads the agent's history and script runs to see what actually fixed it, confirms the checks are green now, and writes a runbook entry: symptoms, cause (or "unconfirmed"), numbered fix steps, verification, and risks. When a script or command sequence did the work, it adds a parameterised script draft. This server doesn't create scripts, so add the draft to the script library yourself after reviewing it.

## When a typed tool doesn't cover it

The raw API toolset reaches the rest of Tactical RMM's API: ask "how do I list automation policies through the API?" and the assistant uses `trmm_api_search` to find the operation, `trmm_api_describe` for its parameters and whether this server's policy allows it, then `trmm_api_get` to read. Writes go through `trmm_api_invoke` under the server's write policy: risky writes need your confirmation like actions do, deletes are off by default, settings and remote execution count as admin, and credential and agent-only endpoints are blocked.

## Approving later

With the opt-in `proposals` toolset on (`MCP_TOOLSETS=default,proposals`), the assistant, or a runner overnight, can propose a write instead of doing it: "propose restarting Spooler on web-01, and say why". `trmm_proposal_create` validates it, runs nothing, and returns a code such as `TP-7K3QX2`.

Later, from any client that can show a confirmation prompt, start from **`review_proposals`**. The assistant lists what's pending, checks that the agent's current state still supports each proposal, and recommends approve or reject. When you approve, your client asks you to confirm and the write runs once, as you; the result shows its read-back, and a note on the agent records who proposed and who approved it. Rejected proposals never run, and pending ones expire after a day.

This works even where the `actions` toolset is off: the assistant can't run anything itself, but a person can approve exactly what it proposed.

## Letting the alert worker investigate first

If the operator has turned on the alert worker ([SETUP.md#alert-worker](SETUP.md#alert-worker)), alerts that match its rules are investigated before you see them. Look for its notes on the agent ("Alert worker (rule …) on alert …") and for proposals whose reason starts with `[alert worker, rule …]`. Review those with **`review_proposals`** like any other: the worker never runs anything itself, and its proposal runs only if you approve it.

## Automating with a runner

To have alerts or a schedule kick off work in an external system (a ticket, a page, an automated triage), configure triggers (`TRMM_TRIGGERS_FILE`) and point them at a runner. [INTEROP-SPEC.md](INTEROP-SPEC.md) covers the deliveries, verifying their signatures, getting a headless token, and a runner lifecycle that stays within the write policy. From a chat, `trmm_triggers_list` shows the configured triggers and `trmm_trigger_fire` fires an on-demand one by hand.

## Tips

- **Stale data:** reads are cached briefly (see the README's Caching section), and writes made through this server evict what they change. If you changed something in Tactical RMM's own UI and the assistant hasn't noticed, ask it to clear the cache (`trmm_clear_cache`).
- **Big fleets:** list tools return a count, a total and `more_available`. Ask for filters (client, site, status, `needs_reboot`) rather than everything.
- **What did the assistant do?** Tactical RMM's audit log records the changes, commands and scripts run under your user; `trmm_list_audit_logs` searches it from the chat.
