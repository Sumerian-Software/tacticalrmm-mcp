#!/usr/bin/env bash
# Runs the working tree as a stdio MCP server in Docker, for an MCP client such as Claude Code (see CONTRIBUTING).
# stdout carries MCP JSON-RPC only: everything else goes to stderr.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=scripts/user-secrets.sh
source "$root/scripts/user-secrets.sh"
: "${TRMM_URL:?set TRMM_URL with dotnet user-secrets set TRMM_URL https://api.example.com}"
port="${HTTP_PORT:-3000}"

docker build -q -t tacticalrmm-mcp:local-dev "$root" >&2

# Clients may start several instances (Claude Desktop does); they share the token volume, and only the first can bind the sign-in port.
publish=()
if ! (exec 3<>"/dev/tcp/127.0.0.1/${port}") 2>/dev/null; then
  publish=(-p "127.0.0.1:${port}:${port}")
fi
cache_env=()
for name in $(compgen -e | grep '^TRMM_CACHE' || true); do
  cache_env+=(-e "$name")
done

exec docker run -i --rm --init \
  --name "tacticalrmm-mcp-local-$$" \
  ${publish[@]+"${publish[@]}"} \
  -v tacticalrmm-mcp-local-data:/app/data \
  -w /app/data \
  ${secrets_env[@]+"${secrets_env[@]}"} \
  -e TRMM_URL -e TRMM_AUTH_METHODS -e TRMM_API_KEY \
  -e HTTP_PORT="$port" \
  -e AUTH_BASE_URL="http://localhost:${port}" \
  -e TRMM_TOKEN_STORE=/app/data/tokens.json \
  -e TRMM_DPKEY_DIR=/app/data/dp-keys \
  -e HTTP_BIND_ALL=1 \
  -e TRMM_AUTO_OPEN_LOGIN=0 \
  -e TRMM_LOG_UPSTREAM_ERRORS="${TRMM_LOG_UPSTREAM_ERRORS:-0}" \
  -e LOG_FORMAT="${LOG_FORMAT:-text}" \
  ${cache_env[@]+"${cache_env[@]}"} \
  --entrypoint dotnet \
  tacticalrmm-mcp:local-dev /app/TacticalRmmMcp.dll
