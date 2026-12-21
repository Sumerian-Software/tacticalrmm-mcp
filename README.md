# Tactical RMM MCP Server

[![CI](https://github.com/Sumerian-Software/tacticalrmm-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/Sumerian-Software/tacticalrmm-mcp/actions/workflows/ci.yml)
[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](LICENSE)

An [MCP](https://modelcontextprotocol.io/) server for [Tactical RMM](https://github.com/amidaware/tacticalrmm). It lets **Claude**, **ChatGPT**, **GitHub Copilot**, **Gemini** or any other MCP client work with your agents, checks, alerts, scripts and clients. Every call runs **as the signed-in Tactical RMM user**, through Tactical RMM's own **SSO** or a local sign-in.

> **Disclaimer:** This is an independent open-source project. It is not affiliated with, endorsed by, or supported by Amidaware.

Release history is in [GitHub Releases](https://github.com/Sumerian-Software/tacticalrmm-mcp/releases). Container images are published as semver tags on [GitHub Container Registry](https://github.com/orgs/Sumerian-Software/packages/container/package/tacticalrmm-mcp) (`ghcr.io/sumerian-software/tacticalrmm-mcp:<version>`). Releases up to 0.1.0-alpha.6 are also on Docker Hub as `redanthrax/tacticalrmm-mcp:<version>`; later ones are on GHCR only.

## Highlights

### Sign in as yourself, with Tactical RMM SSO
- **Real per-user sessions:** Users sign in through Tactical RMM's SSO providers (Entra ID, Google, Okta, any OIDC). Tactical RMM issues them a dashboard token, so role permissions, client/site restrictions and the audit log apply to everything the assistant does. No shared admin key sits behind the tools.
- **Works with Tactical RMM as it ships:** You don't patch Tactical RMM or change the identity provider. You either run the server on a subdomain of the Tactical RMM domain, or proxy one path on the API host. See [docs/SETUP.md#sso](docs/SETUP.md#sso).
- **Local sign-in too:** username, password and TOTP for installs without SSO, and API keys for desktop use and headless runners.

### Typed tools for day-to-day RMM work
- Agents (status, hardware, checks, tasks, software, Windows updates, services, history, notes, maintenance mode), clients and sites, alerts (list, resolve, snooze), the script library and run history, and the audit log.
- An opt-in **actions** toolset (send command, run script, reboot, run checks or tasks, service start/stop/restart, update scan/install, agent recovery). Each action previews first and runs only after explicit confirmation.

### The whole Tactical RMM API, under a policy
- A bundled OpenAPI catalog of all 339 Tactical RMM operations, generated from the Tactical RMM source. `trmm_api_search`, `trmm_api_describe`, `trmm_api_get` and `trmm_api_invoke` reach anything the typed tools don't.
- Every operation has a risk tier. Remote execution and settings count as `admin`, deletes are off by default, and agent-only and credential endpoints are blocked. A read-only switch and allow/deny lists sit on top. See [docs/MCP-SURFACE.md](docs/MCP-SURFACE.md).

### Alert automation
- **Alert webhook → event inbox:** a Tactical RMM URL action posts alert failures and resolutions to the server. MCP clients and scheduled tasks work them as a queue (`trmm_events_list` / `claim` / `complete`).
- **Triggers:** route alert events, cron schedules or on-demand fires to any external runner as HMAC-signed CloudEvents 1.0 ([docs/triggers.example.json](docs/triggers.example.json)).
- **Claude Code channel:** push new alert events into a running Claude Code session (`--channel`).
- **Approve later:** a model or runner proposes a write (`trmm_proposal_create`); a technician approves it from any client that can confirm, and it runs once, as them.
- **Alert worker:** alerts matching your rules are investigated by a model of your choice (any OpenAI-compatible API or Anthropic), read-only, which can propose a fix for a technician to approve.

### Production deployment
- One binary, three modes: desktop **stdio**, **Docker** (HTTP) and **Kubernetes** (Helm; non-root, read-only rootfs, NetworkPolicy).
- OAuth 2.1 with PKCE for MCP clients, dynamic client registration guarded by redirect allowlists or initial access tokens, and encrypted token storage in a file or Redis.
- A read cache (memory or Redis) that alert webhooks evict, Prometheus `/metrics`, and secret redaction in every result.

## Documentation

| Guide | What's inside |
|---|---|
| [Usage guide](docs/USAGE-GUIDE.md) | Worked examples: morning review, working an alert, handoffs and ticket notes, patch day, maintenance windows, runbooks |
| [Setup & Deployment](docs/SETUP.md) | Sign-in and SSO (both deployment options, troubleshooting), stdio, Docker, Helm, alert webhook, configuration reference |
| [MCP Surface](docs/MCP-SURFACE.md) | Toolsets and tools, actions safety, raw API tiers and policy, prompts, resources |
| [Interop spec](docs/INTEROP-SPEC.md) | For runner authors: trigger deliveries, signature verification, `client_credentials`, runner lifecycle |
| [Regenerating the API spec](tools/spec/README.md) | Building the OpenAPI catalog for another Tactical RMM version |

## Quick setup

| Mode | Command | Sign-in |
|---|---|---|
| Local (stdio) | `dotnet run` (an MCP client starts it) | local sign-in or `TRMM_API_KEY` |
| Docker (HTTP) | `docker compose up -d` | SSO and/or local |
| Kubernetes | `helm upgrade --install tacticalrmm-mcp helm/tacticalrmm-mcp` | SSO and/or local |

1. Set `TRMM_URL` (the Tactical RMM **API** URL): `dotnet user-secrets set TRMM_URL https://api.example.com` when running from source, or an environment variable for Docker and Kubernetes. See [docs/SETUP.md#configuration](docs/SETUP.md#configuration).
2. For SSO, choose a deployment option from [docs/SETUP.md#sso](docs/SETUP.md#sso). For example, run the server at `https://mcp.example.com` and add `mcp.example.com` to Tactical RMM's `ALLOWED_HOSTS`.
3. Add `https://mcp.example.com/mcp` to your MCP client as a remote server, then sign in when the client asks.

## Caching

Reads are cached per sign-in session, so one user never sees another user's cached data. `TRMM_CACHE=memory` (the default) caches in the process. `TRMM_CACHE=redis` shares the cache across replicas, encrypted.

| Tier | TTL | Default | What it covers |
|---|---|---|---|
| `reference` | 15 min | on | Configuration that rarely changes: the script library, alert templates, custom fields, automation policies, URL actions, schedules, roles |
| `list` | 30 s | on | Collections: agents, clients, sites, alerts |
| `entity` | 60 s | off | Single records: an agent, its checks, tasks, software and updates; a client, alert or script |

`TRMM_CACHE_TIERS` picks the tiers (`reference,list` by default). `TRMM_CACHE_<TIER>_TTL_SECONDS` changes a TTL.

**Eviction:**
- **Writes:** typed and raw API writes evict what they change, for every session.
- **Alert webhooks:** they evict alert and check reads, and the read of the agent they name. With the webhook on, alert reads are cached even when their tier is off.
- **Changes made in Tactical RMM's own UI:** these show up when the TTL runs out.
- **Manual:** `trmm_clear_cache` clears the caller's session.

**Never cached:** live agent data (services, processes), history, notes, pending actions, the audit log, and sensitive reads such as settings, the key store and MeshCentral URLs.

## Security

- MCP clients never see Tactical RMM tokens: they hold opaque `mcp_…` tokens that rotate, and a refresh token only works for the client it was issued to.
- Tactical RMM credentials are encrypted at rest with ASP.NET DataProtection, and the key ring itself is encrypted with `TRMM_DPKEY_SECRET` or a certificate (`TRMM_DPKEY_CERT_FILE`); HTTP mode won't start without one.
- HTTP mode refuses to start with open client registration and no redirect allowlist.
- Tool results redact secret-like fields. Alert messages, check output and other endpoint-sourced text are flagged as untrusted data.
- See [SECURITY.md](SECURITY.md) to report a vulnerability.

## Metrics

Set `MCP_METRICS_ENABLED=1` and `MCP_METRICS_TOKEN`, then scrape `/metrics` with `Authorization: Bearer <token>`. The metrics cover sessions, OAuth flows, cache hits and evictions, event inbox counters and trigger deliveries.

## License

Tactical RMM MCP is free software from Sumerian Software, licensed under the [GNU Affero General Public License v3](LICENSE); see [NOTICE](NOTICE). If you modify it and let others use it over a network, you must offer them your modified source. Running it unmodified for your own organisation carries no such obligation. Releases up to 0.1.0-alpha.6 were published under the MIT license.
