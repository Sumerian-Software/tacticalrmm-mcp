# Changelog

All notable changes to this project are documented here. Version numbers match [GitHub Releases](https://github.com/Sumerian-Software/tacticalrmm-mcp/releases) and GitHub Container Registry semver tags (`ghcr.io/sumerian-software/tacticalrmm-mcp:<version>`). Releases up to 0.1.0-alpha.6 are also on Docker Hub as `redanthrax/tacticalrmm-mcp:<version>`.

## [0.1.0-alpha.12] - 2026-12-26

### Changed
- Saved sign-ins stay readable when the server starts in a different folder. Everyone has to sign in once more after this update, and MCP clients that registered themselves have to register again.

### Fixed
- Confirmation prompts work with clients on the 2026-07-28 MCP protocol, and accepting the prompt is enough: there is no checkbox to tick.
- Action tool descriptions say that the user approves in the client's prompt, so the model no longer reports a missing preview.

## [0.1.0-alpha.11] - 2026-12-23

### Added
- The tool list leaves out tools the user's Tactical RMM role doesn't allow (`MCP_HIDE_DENIED_TOOLS`, on by default), and tools that write when the server is read-only.

### Security
- Raw API: registry changes, report templates and runs, URL action runs, and file rename and extract are `admin`; agent edits need confirmation; paths with empty segments are refused; read-only mode refuses GETs that change something.
- The agent resource accepts agent ids only.
- Key store values in the audit log, and values whose sibling name looks secret, are redacted.
- Confirmation prompts show the query string, the whole body and which fields are hidden, and script environment variable values. A body too long to show is refused, and a prompt that fails stops the write.
- `/token`, `/register` and the sign-in endpoints accept at most 64 KB, and a slow `/token` body no longer holds a thread. `/register` takes at most 10 redirect URIs.
- Clients that a user has signed in through are no longer evicted to make room for new registrations.
- `TRUSTED_PROXY_CIDRS` accepts plain IP addresses and stops startup on an entry it can't read. `docker-compose.yml` passes it through.
- Redis: replaying a rotated refresh token revokes the session for the session's whole lifetime.
- The desktop sign-in listener checks the Host header when `HTTP_BIND_ALL=1` too.
- Resource contents are marked as private to the user, so MCP clients and proxies don't share cached copies.
- Release images are built without the shared CI cache.

### Fixed
- SSO sign-in through a path on the API host (`TRMM_SSO_BASE_URL=https://api.example.com/mcp-sso`) failed at the confirmation page.
- A Tactical RMM server error during local sign-in no longer counts as a failed password.

## [0.1.0-alpha.10] - 2026-12-23

### Changed
- The sign-in, consent, error and desktop status pages follow the Sumerian Software styleguide, in light and dark. Their stylesheets and font are served from `/signin/assets/`.

### Removed
- Alert automation: the event inbox (`events` toolset, `triage_inbox`), triggers (`triggers` toolset, `TRMM_TRIGGERS_*`), the Claude Code channel (`--channel`), proposals (`proposals` toolset, `review_proposals`) and the alert worker (`TRMM_ALERT_WORKER_*`), with their resources, metrics, settings, Helm values and the interop spec. Remove `events`, `triggers` and `proposals` from `MCP_TOOLSETS`, and their tools from `MCP_ENABLED_TOOLS`: the server refuses to start on names it doesn't know. The alert webhook stays and evicts cached reads; existing URL actions keep working.

### Fixed
- Signing in when Tactical RMM doesn't answer (timeout or refused connection) showed a bare HTTP 500. The sign-in page now says Tactical RMM didn't answer, and those attempts don't count toward the username lockout. SSO start and provider listing handle timeouts the same way.

## [0.1.0-alpha.9] - 2026-12-21

### Added
- Alert worker (off unless `TRMM_ALERT_WORKER_RULES_FILE` is set): alerts matching operator-written rules are investigated by a model, read-only through this server's own MCP tools as a chosen Tactical RMM user, which may propose one write for a technician to approve and add a note on the agent. Provider-agnostic: any OpenAI-compatible API (`TRMM_ALERT_WORKER_PROVIDER=openai`) or Anthropic. Runs once per alert and rule, with daily, token and time limits. See SETUP.md "Alert worker" and docs/alert-worker.example.json.

### Changed
- Development happens on `dev`, the default branch; `master` holds released code.

## [0.1.0-alpha.8] - 2026-12-21

### Added
- Proposals (opt-in `proposals` toolset): `trmm_proposal_create`, `trmm_proposal_list`, `trmm_proposal_approve` and `trmm_proposal_reject`, the `review_proposals` prompt and the `trmm://proposals` resource. A model or headless runner proposes a typed write; a person approves it in their client's confirmation prompt, and it runs once, as them, with the write policy checked again. `client_credentials` sessions can't approve. `TRMM_PROPOSAL_TTL_HOURS` and `TRMM_PROPOSAL_MAX_PENDING` configure expiry and the pending limit.
- `trmm_fleet_summary`: fleet health per client and in total (online, offline, overdue, stale, needing a reboot, patches pending, maintenance mode, failing checks), with failing checks grouped by type across up to 50 agents and progress while it reads them. `client_health_check` uses it.
- Prompts: `incident_handoff` (a handoff for the next technician on an agent or alert), `psa_ticket_note` (RMM findings written as a PSA ticket note, customer-safe or internal), `patch_compliance_review` (a client's or site's pending updates and reboots) and `document_fix` (a fix turned into a runbook entry and a script draft). Each follows its toolsets, and offers notes or update actions only when writes or the actions toolset allow them.
- `trmm_set_maintenance_mode`, `trmm_update_alert` and `trmm_service_action` re-read what they changed and return `read_back`: how many targets were checked and applied, and which didn't end up in the requested state.
- Trigger deliveries for alert events carry `event_id`, the inbox entry to claim with `trmm_events_claim`, so runners no longer have to look it up.

## [0.1.0-alpha.7] - 2026-12-21

### Changed
- The project moved to [Sumerian Software](https://github.com/Sumerian-Software/tacticalrmm-mcp). Images are published to `ghcr.io/sumerian-software/tacticalrmm-mcp` instead of Docker Hub, and the Helm chart's default repository points there.
- Relicensed under the GNU AGPL v3; see LICENSE and NOTICE, which the image now ships. Releases up to 0.1.0-alpha.6 stay under MIT.
- Settings come from environment variables and `dotnet user-secrets`; `.env` files are no longer read. Move a local `.env` into user secrets (`dotnet user-secrets set TRMM_URL ...`). `scripts/local-mcp.sh` and `scripts/local-channel.sh` pass your user secrets to the container and need `jq`.

### Fixed
- The server read user secrets under another project's id, and most settings ignored user secrets.

## [0.1.0-alpha.6] - 2026-12-19

### Security
- Action tools (run command, run script, reboot, services, checks, tasks, Windows updates, recovery) no longer run on `confirm=true` alone when the client can't ask the user. The preview returns a `confirmation_token`, and the action runs only when the same call comes back with `confirm=true` and that token: once, for that exact action and session, within 5 minutes. The token proves a preview was returned, not that a person saw it; `TRMM_REQUIRE_HUMAN_CONFIRMATION=true` still requires the user's own confirmation.

## [0.1.0-alpha.5] - 2026-12-18

### Security
- The DataProtection key ring is encrypted at rest by default: with `TRMM_DPKEY_SECRET` (AES-256-GCM, at least 32 characters), a certificate, or DPAPI on Windows. HTTP mode refuses to start without one (`TRMM_DPKEY_UNENCRYPTED=1` for testing). The Helm chart requires `dataProtection.secret.existingSecret` or a certificate. Keys written before this stay readable; new keys are encrypted.
- Refresh tokens are bound to the client they were issued to. A refresh token presented by another client, or without `client_id`, revokes the session.
- The release SBOM tool is installed only from a package whose SHA-512 matches the pin, and releases need a reviewer's approval in the `release` environment, which only `v*` tags may use.

## [0.1.0-alpha.4] - 2026-12-18

### Security
- Desktop (stdio) mode acts only as the session made by its own `/login` page. A session another local program creates through the localhost OAuth endpoints can no longer become the identity the desktop server acts as. Desktop users signed in before this change sign in once more.

## [0.1.0-alpha.3] - 2026-12-18

### Security
- Raw API paths that percent-encode a letter, digit or `-._~` are refused. The catalog matched the encoded text while Tactical RMM routed the decoded one, so `/clients/d%65ployments/` passed as a client read and `/agents/bulkrec%6Fvery/` as an agent read, even in read-only mode.
- Writes that set an automation policy, alert template, Windows update policy or custom fields, at any depth in the body, need the user's confirmation: they end in scripts running on agents.
- Report previews are admin-tier, URL actions are sensitive reads, and redaction masks URL action headers and bodies, secret `NAME=value` items and secrets inside JSON stored as text.
- SSO asks the user to allow access after signing in, bound to a cookie in that browser, so a link straight to `/sso/start` can't skip the consent page.
- Confirmation prompts show the concrete request, its target and its redacted body; command and script prompts show the shell, the account and environment variable names.
- `trmm_set_maintenance_mode`, `trmm_update_alert` and `trmm_add_agent_note` honour `TRMM_API_DENY`/`TRMM_API_ALLOW`, and client- or site-wide maintenance and alert updates ask the user.
- The event inbox filters what the caller can see before paging, so hidden events can't fill a page or stall the Claude Code channel; Redis listings scan at most 5,000 entries.
- `trmm_trigger_fire` fires only for agents and alerts the caller can see, and is limited per caller as well as per trigger. Resource subscriptions accept only agents the caller can see, at most 100 per session.
- Local sign-in reserves each attempt before calling Tactical RMM, counts only wrong passwords and codes, and evicts the oldest usernames first; duplicate session cookies are counted whatever their case.
- The release image scan also allows CVE-2026-124747 (busybox `wget`) until 2026-12-31, for the same reason as CVE-2026-38754: the arm64 fix isn't published yet, and the server never runs `wget`.
- Releases scan the pushed image digest before signing it, and the SBOM tool runs in its own job without the signing identity. CI and CodeQL run on `main`.

### Changed
- The Helm chart deploys with `Recreate` when the token store is a file.

## [0.1.0-alpha.2] - 2026-12-17

### Added
- An allowlisted `http://localhost` callback in `MCP_DCR_ALLOWED_REDIRECT_URIS` matches on any port (RFC 8252 section 7.3), so native clients such as Claude Code, which listen on a random port, can register on a server that allows only listed callbacks.

### Security
- The release image scan allows CVE-2026-38754 (busybox) until 2026-12-31: Alpine has published the fix for x86_64 but not yet for aarch64, and the server never runs a shell.

## [0.1.0-alpha.1] - 2026-12-17

### Security
- Raw API paths with encoded separators or dot segments (`%2F`, `%2e%2e`) are refused, so a call can only reach the Tactical RMM route the policy checked.
- When the MCP client can ask the user, confirm-tier writes and actions always ask, whatever `confirm` or token the model sends. `TRMM_REQUIRE_HUMAN_CONFIRMATION=true` refuses them on clients that can't ask.
- Raw API reads that can return secrets (keystore, server settings, MeshCentral session links, installer deployments) are off unless `TRMM_API_ALLOW_SENSITIVE_READS=true`, and login tokens in URLs are masked.
- The sign-in page always shows which address will get access before SSO or local sign-in starts, and sign-in pages can't be framed; OAuth and sign-in responses are `no-store`.
- An SSO callback carrying more than one Tactical RMM session cookie is refused, so a sibling host can't plant its own session.
- Local sign-in allows five attempts per sign-in link, five failures per username in 15 minutes, and ten attempts per client IP a minute, and browser sign-in pages are rate-limited by IP alone.
- Typed actions honour `TRMM_API_ALLOW` and routes the catalog blocks, and deny or allow patterns match the concrete path as well as the catalog route, in both typed and raw calls.
- `trmm_trigger_fire` checks `agent_id` and `event_name`, asks the user before a real fire where the client can ask, and allows ten hand-fired deliveries per trigger a minute. Trigger dedupe lasts as long as the inbox's (24 hours).
- The event inbox shows, claims and completes only events for agents the signed-in user can see in Tactical RMM, and records the Tactical RMM username of whoever claims or completes one.
- `.env` is read from the working directory only and never overrides the environment. HTTP mode refuses `http://` URLs that aren't localhost (`MCP_ALLOW_HTTP_URLS=1` to test). The webhook secret must be at least 32 characters.
- The Tactical RMM client doesn't follow redirects, log values lose every control character, the in-memory dedupe set is capped, the desktop sign-in listener only answers to loopback host names, and the Helm NetworkPolicy can limit Redis egress (`networkPolicy.redisCidrs`).
- `TRUSTED_PROXY_CIDRS` defaults to loopback, and `X-Forwarded-Host` is ignored. The Helm chart sets the private ranges, behind its NetworkPolicy.
- Editing scripts or snippets, creating or editing checks and tasks, and installing software are admin-tier; deleting reporting assets is destructive.

### Added
- **Per-user sign-in through Tactical RMM SSO:** the server drives Tactical RMM's allauth SSO redirect, hands the browser the pre-login session cookie on Tactical RMM's cookie domain, and trades the signed-in session for a knox token on its callback. It works when the server runs on a subdomain listed in `ALLOWED_HOSTS`, or when its `/sso` routes are proxied through the Tactical RMM API host (`TRMM_SSO_BASE_URL`).
- **Local sign-in** with username, password and TOTP; `TRMM_API_KEY` for desktop stdio; `client_credentials` backed by `TRMM_SERVICE_API_KEY` for headless runners.
- **OAuth 2.1 for MCP clients**, with PKCE, dynamic client registration guards, rotating refresh tokens and encrypted file or Redis session storage. A session ends when its knox token lapses or Tactical RMM rejects it.
- **Typed tools** for agents, checks, tasks, software, Windows updates, services, Windows event logs, notes, maintenance mode, clients and sites, alerts, scripts and script history, and the audit log.
- **`trmm_get_event_log`** reads an agent's System, Application or Security log and by default returns only errors and warnings, with identical events merged and per-level totals: about 1k tokens for a day of a server's System log, against about 34k for the raw endpoint.
- **Compact results:** tools return compact JSON with one record per line, and the wide lists show the columns a model needs by default. `trmm_list_agent_services` shows name, display name, status and start type (`attention=true` lists automatic services that aren't running; `detail=true` adds the rest), `trmm_list_scripts` shows id, name, category and shell (`detail=true` for descriptions and arguments), `trmm_list_audit_logs` leaves out each change's new values unless `include_changes=true`, `trmm_get_agent_history` previews commands and output in 150 characters unless `full=true`, and `trmm_list_agent_software` and `trmm_list_agent_updates` leave out uninstall commands and update descriptions unless `detail=true`. Tool schemas drop the generated null types and defaults of optional parameters.
- **`trmm_list_agent_processes`** shows an agent's top processes by memory or CPU, with machine totals and a name search.
- **Opt-in `actions` toolset** to send commands, run scripts, reboot, run checks or tasks, start/stop/restart services, scan for and install updates, and recover agents. Each action previews unless `confirm=true` and honours `TRMM_READ_ONLY` and `TRMM_API_DENY`. `trmm_run_command` and `trmm_run_script` wait up to the tool call limit less 15 seconds (185 s by default, `MCP_TOOL_TIMEOUT_SECONDS`).
- **Raw API access** to all 339 Tactical RMM operations from an OpenAPI spec generated from the Tactical RMM source, with risk tiers (remote execution is `admin`, agent-only and credential endpoints are blocked) and confirmation tokens.
- **Alert webhook receiver** for Tactical RMM URL actions (Bearer or Basic), feeding an event inbox, outbound CloudEvents triggers and the Claude Code channel.
- Prompts (`triage_alerts`, `triage_inbox`, `agent_health_check`, `client_health_check`, `troubleshoot_agent`), resources (`trmm://agents/{agent_id}`, `trmm://clients/{id}`, `trmm://alerts/{id}`), the read cache, Prometheus metrics, Docker image and Helm chart.
