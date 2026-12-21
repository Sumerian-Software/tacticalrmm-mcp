# Contributing to Tactical RMM MCP Server

Thanks for your interest in contributing. This project bridges [Tactical RMM](https://tacticalrmm.com/) to the [Model Context Protocol](https://modelcontextprotocol.io/) so MCP clients can query and manage RMM data safely, as the signed-in Tactical RMM user.

Please read our [Code of Conduct](CODE_OF_CONDUCT.md) before participating.

## Getting started

### Prerequisites

- The [.NET 11 SDK](https://dotnet.microsoft.com/download), or Docker (every command below has a Docker form)
- For testing against a real server: a Tactical RMM instance and a user with TOTP set up (see [docs/SETUP.md](docs/SETUP.md)). Use a test client and test agents for anything that writes

### Build and test

```bash
git clone https://github.com/Sumerian-Software/tacticalrmm-mcp.git
cd tacticalrmm-mcp
dotnet restore TacticalRmmMcp.csproj --locked-mode
dotnet restore tests/TacticalRmmMcp.Tests/TacticalRmmMcp.Tests.csproj
dotnet build TacticalRmmMcp.csproj -c Release --no-restore
dotnet test tests/TacticalRmmMcp.Tests/TacticalRmmMcp.Tests.csproj -c Release
```

Without a local .NET 11 SDK, run the same steps in the SDK image (the Dockerfile pins the same version):

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:11.0.100 sh -c '
  dotnet restore TacticalRmmMcp.csproj --locked-mode &&
  dotnet restore tests/TacticalRmmMcp.Tests/TacticalRmmMcp.Tests.csproj &&
  dotnet build TacticalRmmMcp.csproj -c Release --no-restore &&
  dotnet test tests/TacticalRmmMcp.Tests/TacticalRmmMcp.Tests.csproj -c Release'
```

Add `-v ~/.nuget/packages:/root/.nuget/packages` to reuse your package cache between runs. The main project restores in locked mode from `packages.lock.json`; the test project has no lock file on purpose.

To build the container image: `docker build -t tacticalrmm-mcp:local-dev .`

### Running it

Set `TRMM_URL` and any other settings with `dotnet user-secrets` (see [docs/SETUP.md#configuration](docs/SETUP.md#configuration)):

```bash
dotnet user-secrets set TRMM_URL https://api.example.com
```

- Stdio mode (desktop MCP client): `dotnet run`
- HTTP mode (production-like): `dotnet run -- --http`. It refuses to start with open client registration unless `MCP_DCR_INITIAL_ACCESS_TOKEN` or `MCP_DCR_ALLOWED_REDIRECT_URIS` is set
- Claude Code channel: `dotnet run -- --channel` with `TRMM_CHANNEL_SERVER_URL` set, or `scripts/local-channel.sh`

### Testing changes against a real Tactical RMM server

`scripts/local-mcp.sh` builds the working tree in Docker (no local .NET SDK needed) and runs it as a stdio MCP server, with the OAuth listener on `127.0.0.1:${HTTP_PORT:-3000}` and tokens in the `tacticalrmm-mcp-local-data` volume.

1. Set `TRMM_URL` and, if 3000 is taken, `HTTP_PORT` with `dotnet user-secrets`. Optionally set `TRMM_API_KEY` to skip the sign-in page. The script passes your user secrets to the container (it needs `jq`); variables set in the shell win.
2. Register it with your MCP client. For Claude Code, a project `.mcp.json` (gitignored):
   ```json
   { "mcpServers": { "tacticalrmm-local": { "type": "stdio", "command": "scripts/local-mcp.sh" } } }
   ```
3. Connect, call `trmm_auth_status` and open the `login_url` it returns to sign in with your Tactical RMM username, password and TOTP. The session survives restarts. SSO needs an HTTP deployment under the Tactical RMM domain (docs/SETUP.md#sso).
4. After a code change, reconnect the server: it rebuilds first. A cold rebuild can outlast the client's startup timeout (`MCP_TIMEOUT` in Claude Code), so build once with `docker build -t tacticalrmm-mcp:local-dev .` before reconnecting.

Set `TRMM_LOG_UPSTREAM_ERRORS=1` (user secret or shell) to see Tactical RMM's reason for rejected requests in the server's stderr log.

## Project layout

| Path | Purpose |
| ---- | ------- |
| `Program.cs` | Picks the host mode (`--http`, `--channel`, otherwise desktop stdio) |
| `Modules/` | One folder per module. Each has an `IModuleRegistrar` (`Modules/IModuleRegistrar.cs`) that registers its services; `Modules/Modules.cs` runs them in `Priority` order |
| `Modules/Authentication/` | OAuth 2.1 authorization server, PKCE, DCR, encrypted token storage (file or Redis) |
| `Modules/TacticalRmm/` | Tactical RMM client and credentials (`Services/`), sign-in against Tactical RMM's SSO and local login (`SignIn/`), the read cache (`Caching/`), the API operation catalog and its overlay (`Catalog/`), raw API tools and the write policy (`RawApi/`), the alert webhook receiver (`Endpoints/`) and the event inbox (`Events/`) |
| `Modules/Mcp/` | MCP tools (`TacticalRmmMcpTools.*.cs`, one file per area), the toolset registry (`McpToolsets.cs`), the tool filter pipeline with audit, read-only, time and size limits (`McpServerSetup.cs`, `McpToolLimits.cs`), session instructions and HTTP transport options |
| `Modules/Triggers/` | Outbound CloudEvents triggers for alert events, cron schedules and on-demand fires |
| `Modules/Channel/` | Claude Code channel (`--channel`) |
| `Modules/Common/` | Shared config, security helpers (`SecretEnv`, startup guards, CORS), middleware, metrics, request-path logging (`HotPathLog`) |
| `Modules/Hosting/` | HTTP and stdio host setup |
| `tests/TacticalRmmMcp.Tests/` | xUnit tests; `TestDoubles/` has HTTP stubs and a manual clock |
| `schema/` | The bundled Tactical RMM OpenAPI spec (`tools/spec/` regenerates it) |
| `helm/tacticalrmm-mcp/` | Kubernetes chart |
| `docs/` | Setup guide, MCP surface reference, example trigger routes |
| `scripts/` | `local-mcp.sh`, `local-channel.sh` |

Typed tools get a `TacticalRmmClient` for the caller through `WithClient` and call Tactical RMM directly. A new tool must be added to a toolset in `McpToolsets.cs`, or the server refuses to start, and needs MCP annotations (`ReadOnly`, `Destructive`, `Idempotent`, `OpenWorld`) on its `[McpServerTool]` attribute. Tools that change Tactical RMM are registered as writes so `TRMM_READ_ONLY` refuses them; tools that act on endpoints belong in the opt-in `actions` toolset and go through `RunActionAsync`, which previews unless `confirm=true`.

### Redis tests

Tests for the Redis token store, OAuth flow store, cache and event inbox skip unless `TRMM_TEST_REDIS` points at a Redis they may flush (database 15). CI runs them against a Redis service container:

```bash
docker run -d --rm -p 6379:6379 redis:7-alpine
TRMM_TEST_REDIS=localhost:6379,allowAdmin=true,defaultDatabase=15 dotnet test tests/TacticalRmmMcp.Tests/TacticalRmmMcp.Tests.csproj -c Release
```

Tests that change environment variables or other process-wide state belong to the `ProcessState` collection, which doesn't run in parallel.

## Making changes

1. **Fork** the repository and create a branch from `dev`. Pull requests target `dev`; `master` holds released code.
2. **Keep scope focused**: one logical change per pull request.
3. **Match existing style**: nullable enabled, file-scoped namespaces where used.
4. **Keep comments minimal.** Write one only when the code can't say it: a non-obvious reason, a constraint or workaround that would otherwise be "fixed" back into a bug, or a link to the external documentation a value comes from. Don't restate the code or describe the change; that belongs in the commit message. Keep XML doc comments short where the surrounding code has them.
5. **Zero warnings.** The build runs with `AnalysisMode=All` and `TreatWarningsAsErrors`. Fix warnings rather than suppressing them; if a rule truly doesn't fit, scope the suppression as narrowly as possible and give the reason.
6. **Keep CodeQL clean.** CodeQL runs the `security-and-quality` queries on every PR. Patterns it flags here: `foreach` loops that only filter or map (use LINQ), catch-all `catch (Exception)` outside true boundaries (catch specific exceptions, or filter with `when`), empty catch blocks, overly complex boolean expressions, float equality, `Path.Combine` (use `Path.Join`), and undisposed locals.
7. **Add tests** for security-sensitive or non-trivial logic (`SqlGuard`, auth, the write policy, SQL builders, handlers, anything a tool returns).
8. **Update the docs.** README.md for new tools, env vars or deployment changes (the tool tables list each tool's annotations, and every setting the code reads belongs in the configuration reference in docs/SETUP.md); and a line under `## [Unreleased]` in `CHANGELOG.md` for anything a user or operator would notice.
9. **Keep tenant details out.** The repository is public: no company names, tenant URLs, client, site, ticket or agent ids from a real instance in code, tests, docs, commit messages or PR text. Use placeholders such as `https://api.example.com` and `https://mcp.example.com`.
10. **Run the build and tests** (above) before opening a PR.

## Pull requests

- Describe the problem and your approach; fill in the PR template's test plan.
- Note any Tactical RMM API quirks you discovered.
- Do not commit secrets (tokens, client secrets). Keep local settings in `dotnet user-secrets`.
- Pull requests are merged by rebase, without merge commits, so each commit lands on `dev` as written: keep commits self-contained with clear messages.

CI runs the build, tests (with Redis), a check that `Internal/Generated/` is current, a vulnerable NuGet package scan, a container smoke test and image scan, and CodeQL.

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting. Do not open public issues for security bugs.

## Questions

Open a [GitHub Discussion](https://github.com/Sumerian-Software/tacticalrmm-mcp/discussions) or issue for questions that are not security-sensitive.

## Releases

1. On `dev`, move the `## [Unreleased]` entries in `CHANGELOG.md` under a new `## [x.y.z] - YYYY-MM-DD` heading, and set `version` and `appVersion` in `helm/tacticalrmm-mcp/Chart.yaml` to `x.y.z`. CI fails if these three disagree.
2. Open a pull request from `dev` into `master`. After it merges, tag `master`: `git tag -a vx.y.z -m "..." && git push origin vx.y.z`.
3. Approve the `release` environment deployment. The workflow checks the tag against the CHANGELOG and chart, publishes the signed image, and creates the GitHub release from the CHANGELOG section.
