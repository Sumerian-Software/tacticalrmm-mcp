# Setup & Deployment Guide

- [How sign-in works](#how-sign-in-works)
- [SSO](#sso)
  - [Option A: a subdomain of the Tactical RMM domain](#option-a-a-subdomain-of-the-tactical-rmm-domain)
  - [Option B: a path on the Tactical RMM API host](#option-b-a-path-on-the-tactical-rmm-api-host)
  - [Troubleshooting SSO](#troubleshooting-sso)
- [Local sign-in (username, password, TOTP)](#local-sign-in)
- [Local (stdio)](#local-stdio)
- [Docker (HTTP)](#docker-http)
- [Kubernetes (Helm)](#kubernetes-helm)
- [Connecting MCP clients](#connecting-mcp-clients)
- [Alert webhook](#alert-webhook)
- [Headless callers (client_credentials)](#headless-callers-client_credentials)
- [Configuration](#configuration)
- [Configuration reference](#configuration-reference)

## How sign-in works

Every MCP call runs as a real Tactical RMM user, with that user's role permissions, audit trail and client/site restrictions. No shared admin key sits behind the MCP tools.

1. The MCP client (Claude, VS Code, ChatGPT, …) runs OAuth 2.1 with PKCE against this server (`/authorize`, `/token`, dynamic client registration on `/register`).
2. `/authorize` sends the browser to this server's sign-in page, which offers the methods in `TRMM_AUTH_METHODS`:
   - **SSO**: the Tactical RMM SSO providers (Settings > Global Settings > SSO).
   - **Local**: Tactical RMM username, password and TOTP code.
3. Either way, Tactical RMM issues a dashboard (knox) token for that user. The token stays on this server, encrypted at rest. The MCP client only gets an opaque `mcp_…` token.
4. Tactical RMM extends a knox token each time it's used. If a sign-in sits unused for `TRMM_KNOX_TTL_HOURS` (Tactical RMM's default is 5 hours), it lapses and the MCP client is sent through sign-in again.

## SSO

Tactical RMM's SSO is built on django-allauth. A browser that signs in through an identity provider ends up holding a Django `sessionid` cookie. Tactical RMM scopes that cookie to its **root domain** (for API host `api.example.com`, the cookie domain is `example.com`). The web UI then trades the session for a knox token.

This server takes the web UI's place in that exchange:

1. On `/sso/start` it asks Tactical RMM to begin the provider redirect, with this server's `/sso/callback` as the `callback_url`.
2. It hands the browser the resulting pre-login session cookie, scoped to the Tactical RMM cookie domain, and sends the browser to the identity provider.
3. The identity provider returns to Tactical RMM's own OIDC callback. You don't change anything in the identity provider. Tactical RMM signs the user in and redirects to `/sso/callback`.
4. The browser presents the signed-in session cookie to `/sso/callback`. This server exchanges it at `/accounts/ssoproviders/token/` for a knox token. Tactical RMM then ends the browser session.

Two Tactical RMM rules decide where `/sso/*` can live:

- **Cookie domain**: the browser only sends the `sessionid` cookie to hosts under Tactical RMM's root domain.
- **ALLOWED_HOSTS**: Tactical RMM refuses any `callback_url` whose host isn't in its `ALLOWED_HOSTS` (the API host and the web UI host by default).

`TRMM_SSO_BASE_URL` must therefore be under the root domain, and its host must be in `ALLOWED_HOSTS`. Pick one of the two options below. If neither fits, use [local sign-in](#local-sign-in).

### Option A: a subdomain of the Tactical RMM domain

Run this server at, for example, `https://mcp.example.com` (Tactical RMM at `https://rmm.example.com` and `https://api.example.com`).

1. On the Tactical RMM server, add the MCP host to `ALLOWED_HOSTS` in `/rmm/api/tacticalrmm/tacticalrmm/local_settings.py`, **keeping the API host first**:

   ```python
   ALLOWED_HOSTS = ['api.example.com', 'mcp.example.com']
   ```

   Then restart Tactical RMM (`sudo systemctl restart rmm.service`). Check this setting again after Tactical RMM upgrades.

2. Configure this server:

   ```env
   TRMM_URL=https://api.example.com
   AUTH_BASE_URL=https://mcp.example.com
   # TRMM_SSO_BASE_URL defaults to https://mcp.example.com/sso
   ```

The server must be served over HTTPS. Tactical RMM's session cookie is `Secure`, so browsers won't send it over plain HTTP.

### Option B: a path on the Tactical RMM API host

This option needs no change to Tactical RMM's Django settings: you route a path on the API host to this server in Tactical RMM's nginx. This server can then run anywhere the Tactical RMM host can reach.

1. In Tactical RMM's nginx site for the API host (`/etc/nginx/sites-available/rmm.conf`, the `server` block with `server_name api.example.com`), add:

   ```nginx
   location /mcp-sso/ {
       proxy_pass https://mcp.internal.example.net/sso/;
       proxy_set_header Host $proxy_host;
       proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
       proxy_set_header X-Forwarded-Proto $scheme;
   }
   ```

   Then reload nginx: `sudo nginx -t && sudo systemctl reload nginx`.

2. Configure this server:

   ```env
   TRMM_URL=https://api.example.com
   AUTH_BASE_URL=https://mcp.internal.example.net
   TRMM_SSO_BASE_URL=https://api.example.com/mcp-sso
   ```

   Only `/sso/start` and `/sso/callback` go through the API host. The rest of the OAuth flow stays on `AUTH_BASE_URL`.

### Docker installs of Tactical RMM

The Tactical RMM containers regenerate `local_settings.py` and their nginx configuration at every start. `ALLOWED_HOSTS` is fixed to `API_HOST` and `APP_HOST`, and the session cookie domain comes from `SESSION_COOKIE_DOMAIN`. The practical route is option B, done in a reverse proxy in front of the Tactical RMM containers: route `https://api.example.com/mcp-sso/` to this server's `/sso/` and everything else to Tactical RMM. Set `TRMM_SSO_COOKIE_DOMAIN` to the same value as Tactical RMM's `SESSION_COOKIE_DOMAIN`.

### Choosing the provider

The sign-in page lists every provider Tactical RMM reports. To skip the chooser, set `TRMM_SSO_PROVIDER` to the provider id. The provider id is the provider's name with special characters removed and spaces turned into hyphens, as shown in its callback URL. With `TRMM_AUTH_METHODS=sso` and exactly one provider, the browser goes straight to the identity provider.

### Troubleshooting SSO

| Symptom | Cause | Fix |
|---|---|---|
| Sign-in page shows no SSO button; the server logs "SSO is on but … isn't under the Tactical RMM cookie domain" | `TRMM_SSO_BASE_URL` host isn't under the cookie domain | Use option A or B, or set `TRMM_SSO_COOKIE_DOMAIN` if the default is wrong (for example `example.co.uk`) |
| "Tactical RMM refused the SSO callback URL: its host isn't in ALLOWED_HOSTS" | `invalid_url` from allauth | Add the `TRMM_SSO_BASE_URL` host to `ALLOWED_HOSTS` (option A) or use option B |
| "Tactical RMM reports no SSO providers" | SSO is off in Tactical RMM | Settings > Global Settings > SSO: turn it on and add a provider (needs a sponsorship tier) |
| After the identity provider you land on the Tactical RMM web UI with an error | The browser didn't keep the pre-login cookie (it was blocked, or `/sso/start` was served over HTTP) | Serve `/sso` over HTTPS under the cookie domain; check that the browser accepts cookies for that domain |
| "The Tactical RMM session cookie didn't reach this server" | `/sso/callback` was served from a host outside the cookie domain | Same as the first row |
| "Tactical RMM refused to create a user for this SSO account" | The user's first SSO sign-in, and signup is closed | Sign in once through the Tactical RMM web UI, or check the sponsorship code |

## Local sign-in

`TRMM_AUTH_METHODS` includes `local` by default. The sign-in page posts the username and password to Tactical RMM's `/v2/checkcreds/` and the TOTP code to `/v2/login/`. Users without TOTP are refused: Tactical RMM only issues a dashboard token after TOTP. SSO-only users and users blocked from dashboard login are refused too, and so is everyone except superusers when "block local user logon" is on. Tactical RMM's login throttling applies.

## Local (stdio)

Desktop MCP clients start the server as a subprocess:

```json
{
  "mcpServers": {
    "tacticalrmm": {
      "command": "dotnet",
      "args": ["run", "--project", "/path/to/tacticalrmm-mcp/TacticalRmmMcp.csproj"]
    }
  }
}
```

Set `TRMM_URL` with `dotnet user-secrets set TRMM_URL https://api.example.com` (see [Configuration](#configuration)). The server opens a sign-in page on `http://localhost:3000/login`. SSO can't work here, because `localhost` never receives Tactical RMM's cookie, so stdio mode uses one of these:

- **Local sign-in**: the default. Username, password and TOTP on the local sign-in page.
- **`TRMM_API_KEY`**: a Tactical RMM API key (Settings > Global Settings > API Keys) used until someone signs in. The key acts as the user it belongs to, so create it for a user whose role fits what you'll ask the assistant to do.

## Docker (HTTP)

```bash
export TRMM_URL=https://api.example.com AUTH_BASE_URL=https://mcp.example.com
export TRMM_DPKEY_SECRET="$(openssl rand -hex 32)"   # keep it: the key ring can't be read without it
docker compose up -d
```

Put a TLS-terminating reverse proxy in front (see option A or B above). In HTTP mode the server refuses to start with open client registration and no redirect allowlist. Set `MCP_DCR_ALLOWED_REDIRECT_URIS` to your MCP clients' callbacks (for Claude: `https://claude.ai/api/mcp/auth_callback`; for Claude Code: `http://localhost/callback`, which matches any port), or require `MCP_DCR_INITIAL_ACCESS_TOKEN` on `/register`.

## Kubernetes (Helm)

```bash
helm upgrade --install tacticalrmm-mcp helm/tacticalrmm-mcp \
  --set tacticalrmm.url=https://api.example.com \
  --set ingress.hosts[0].host=mcp.example.com
```

See `helm/tacticalrmm-mcp/values.yaml`. With more than one replica, use the Redis token store (`TRMM_TOKEN_STORE_BACKEND=redis`), so that sign-ins, OAuth flow state are shared.

## Connecting MCP clients

Add `https://mcp.example.com/mcp` as a remote MCP server (in Claude: Settings > Connectors > Add custom connector). The client discovers OAuth from `/.well-known/oauth-protected-resource` and sends the user through the Tactical RMM sign-in. When a sign-in lapses, tools return `authenticated=false`: reconnect the connector.

## Alert webhook

Tactical RMM can call this server whenever an alert fails or resolves. The calls evict cached alert and check reads, so assistants see the change straight away.

1. Set `TRMM_WEBHOOK_SECRET` on this server, at least 32 characters (for example `openssl rand -hex 24`).
2. In Tactical RMM, store the same secret in the Global Key Store (Settings > Global Settings > Key Store) as `mcp_webhook_secret`.
3. Create two URL actions (Settings > Global Settings > URL Actions > Add, type **Web Hook**, method **POST**, URL `https://mcp.example.com/webhooks/tacticalrmm`) with headers:

   ```json
   {"Content-Type": "application/json", "Authorization": "Bearer {{global.mcp_webhook_secret}}"}
   ```

   Body of the failure action:

   ```json
   {
     "event": "alert.failure",
     "alert_id": "{{alert.id}}",
     "agent_id": "{{alert.agent.agent_id}}"
   }
   ```

   The resolved action uses the same body with `"event": "alert.resolved"`.

4. In each alert template (Settings > Alerts Manager), set the failure action to the first URL action and the resolved action to the second.

The server reads the ids only and stores nothing from the call. Basic authentication (`TRMM_WEBHOOK_USERNAME`, default `tacticalrmm-mcp`, with the secret as the password) works too.

## Headless callers (client_credentials)

Scripts and services can get an MCP token without a browser:

```env
MCP_CLIENT_CREDENTIALS_ENABLED=true
MCP_SERVICE_CLIENT_ID=skill-runner
MCP_SERVICE_CLIENT_SECRET_FILE=/run/secrets/mcp/service_client_secret
TRMM_SERVICE_API_KEY_FILE=/run/secrets/trmm/service_api_key
```

Calls made with those tokens act as the Tactical RMM user that owns the API key. Give that user a role with only what the caller needs. The server's toolsets, read-only switch and raw API policy apply as for any user.

Request a token, authenticating with HTTP Basic (`client_secret_basic`) or form fields (`client_secret_post`), not both:

```bash
curl -s https://mcp.example.com/token \
  -u "skill-runner:$MCP_SERVICE_CLIENT_SECRET" \
  -d grant_type=client_credentials \
  -d resource=https://mcp.example.com/mcp
```

Send it as `Authorization: Bearer mcp_…` to `/mcp`. There's no refresh token: request a new access token when it expires (`MCP_ACCESS_TOKEN_TTL_SECONDS`, default 3600).

## Configuration

The server reads each setting from an environment variable, and otherwise from the project's [user secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets), which live in your user profile outside the checkout. An environment variable wins over a user secret of the same name.

- **From source (stdio or `dotnet run -- --http`):** use user secrets.

  ```bash
  dotnet user-secrets set TRMM_URL https://api.example.com
  dotnet user-secrets set TRMM_API_KEY <key>
  dotnet user-secrets list
  ```

  `scripts/local-mcp.sh` passes the same user secrets to its container, so it needs no local .NET SDK beyond the one-time `dotnet user-secrets set` (or edit `secrets.json` by hand: `~/.microsoft/usersecrets/<id>/secrets.json`, `%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json` on Windows, with `<id>` the `UserSecretsId` in `TacticalRmmMcp.csproj`). It needs `jq` to read it.
- **Docker and Kubernetes:** use environment variables, and give secrets as files with the `_FILE` variants (Docker or Kubernetes secrets, a CSI driver).

## Configuration reference

| Variable | Default | Meaning |
|---|---|---|
| `TRMM_URL` | (required) | Tactical RMM API URL |
| `TRMM_AUTH_METHODS` | `sso,local` | Sign-in methods offered |
| `TRMM_SSO_BASE_URL` | `<public URL>/sso` | Where browsers reach `/sso/start` and `/sso/callback` |
| `TRMM_SSO_COOKIE_DOMAIN` | API host minus its first label | Tactical RMM's `SESSION_COOKIE_DOMAIN` |
| `TRMM_SSO_PROVIDER` | (chooser) | Provider id to use without a chooser |
| `TRMM_SESSION_COOKIE_NAME`, `TRMM_CSRF_COOKIE_NAME` | `sessionid`, `csrftoken` | Django cookie names |
| `TRMM_KNOX_TTL_HOURS` | `5` | Tactical RMM's knox `TOKEN_TTL` |
| `TRMM_API_KEY` | | Stdio only: API key used until someone signs in |
| `AUTH_BASE_URL` | `http://localhost:<HTTP_PORT>` | This server's external URL |
| `TRMM_PUBLIC_URL` | `AUTH_BASE_URL` | Base for login links |
| `HTTP_PORT` | `3000` | Listening port |
| `TRMM_TOKEN_STORE_BACKEND` | `file` | `file` or `redis` |
| `TRMM_TOKEN_STORE` | `./data/tokens.json` | File store path |
| `TRMM_REDIS_CONNECTION` | | Redis connection string |
| `TRMM_DPKEY_DIR` | `./data/dp-keys` | DataProtection key directory |
| `TRMM_DPKEY_SECRET` (`_FILE`) | | Encrypts the key ring (AES-256-GCM); at least 32 characters. HTTP mode refuses to start without this or `TRMM_DPKEY_CERT_FILE`; Windows desktop uses DPAPI when neither is set. Keep it outside the data volume. `TRMM_DPKEY_UNENCRYPTED=1` skips the check (testing only) |
| `MCP_TOOLSETS` | `default` | Toolsets to expose; see [MCP-SURFACE.md](MCP-SURFACE.md) |
| `MCP_ENABLED_TOOLS` | | Further restrict to these tools |
| `MCP_HIDE_DENIED_TOOLS` | `true` | Leave out of the tool list what the user's Tactical RMM role doesn't allow |
| `TRMM_READ_ONLY` | `false` | Refuse every write |
| `TRMM_API_MAX_TIER`, `TRMM_API_ALLOW_ADMIN`, `TRMM_API_ALLOW_DELETE`, `TRMM_API_ALLOW`, `TRMM_API_DENY` | | Raw API write policy |
| `TRMM_API_ALLOW_SENSITIVE_READS` | `false` | Lets the raw API read keystore values, server settings, MeshCentral session links and installer deployments |
| `TRMM_REQUIRE_HUMAN_CONFIRMATION` | `false` | Refuses confirm-tier writes and actions when the MCP client can't ask the user. Clients that can ask always do, whatever `confirm` the model sends |
| `TRMM_SPEC_FILE` | (bundled) | OpenAPI spec for another Tactical RMM version |
| `TRMM_CACHE`, `TRMM_CACHE_TIERS` | `memory`, `reference,list` | Read cache (see the README's Caching section) |
| `TRMM_CACHE_MAX_ENTRY_BYTES`, `TRMM_CACHE_MEMORY_LIMIT_MB` | `4194304`, `256` | Largest cacheable response, and the in-memory cache's total size. The agent list is cached trimmed (about 630 bytes per agent), so the default fits roughly 6,600 agents; a larger read is fetched every time and logged as a warning |
| `TRMM_WEBHOOK_SECRET` | | Turns on `/webhooks/tacticalrmm`; at least 32 characters |
| `MCP_ALLOW_HTTP_URLS` | | HTTP mode refuses `http://` for `TRMM_URL`, `AUTH_BASE_URL`, `PUBLIC_BASE_URL` and `TRMM_SSO_BASE_URL` unless they're localhost; `1` skips that (local testing only) |
| `MCP_DCR_ALLOWED_REDIRECT_URIS`, `MCP_DCR_INITIAL_ACCESS_TOKEN` | | Client registration guards (HTTP mode needs one) |
| `MCP_CORS_ALLOWED_ORIGINS` | | Browser origins allowed to call the server |
| `TRUSTED_PROXY_CIDRS` | loopback | IP addresses or CIDR ranges of reverse proxies whose `X-Forwarded-For`/`-Proto` are trusted. Set it to your proxy's address range, or every client shares the proxy's rate limits; anything in the range can claim any client IP. The server refuses to start on an entry it can't read |
| `MCP_METRICS_ENABLED`, `MCP_METRICS_TOKEN` | | Prometheus `/metrics` |
| `TRMM_TIMEZONE` | UTC | Organisation time zone for date hints |
| `MCP_TOOL_TIMEOUT_SECONDS` | `200` | Longest a tool call may run (1 to 230) |
| `MCP_ACCESS_TOKEN_TTL_SECONDS`, `MCP_SESSION_MAX_AGE_DAYS` | `3600`, `30` | MCP access token lifetime, and how long a sign-in lasts before the user must sign in again |
| `LOG_FORMAT` | `text` | `text` or `json` |

Every secret also accepts a `_FILE` variant that names a file holding the value.
