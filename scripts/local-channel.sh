#!/usr/bin/env bash
# Runs the Claude Code channel (--channel) in Docker, so no local .NET SDK is needed (see README, "Claude Code channel").
# stdout carries MCP JSON-RPC only: everything else goes to stderr.
# Set TRMM_MCP_IMAGE to run a published image instead of building the working tree.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=scripts/user-secrets.sh
source "$root/scripts/user-secrets.sh"
: "${TRMM_CHANNEL_SERVER_URL:?set TRMM_CHANNEL_SERVER_URL to the MCP endpoint of your HTTP deployment, with dotnet user-secrets or in the shell}"
port="${TRMM_CHANNEL_CALLBACK_PORT:-3335}"

image="${TRMM_MCP_IMAGE:-}"
if [[ -z "$image" ]]; then
  image=tacticalrmm-mcp:local-dev
  docker build -q -t "$image" "$root" >&2
fi

# Another session's channel may hold the sign-in port; only one needs it, and they share the sign-in.
publish=()
if ! (exec 3<>"/dev/tcp/127.0.0.1/${port}") 2>/dev/null; then
  publish=(-p "127.0.0.1:${port}:${port}")
fi
channel_env=()
for name in $(compgen -e | grep '^TRMM_CHANNEL_' | grep -vE '^TRMM_CHANNEL_(DATA_DIR|CALLBACK_PORT)$' || true); do
  channel_env+=(-e "$name")
done

# The sign-in redirect comes back to 127.0.0.1:<port> on this machine; the container can't open a browser,
# so the sign-in link arrives in the Claude Code session instead.
exec docker run -i --rm --init \
  --name "tacticalrmm-mcp-channel-$$" \
  ${publish[@]+"${publish[@]}"} \
  -v tacticalrmm-mcp-channel-data:/app/data \
  ${secrets_env[@]+"${secrets_env[@]}"} \
  -e TRMM_CHANNEL_DATA_DIR=/app/data/channel \
  -e TRMM_CHANNEL_CALLBACK_PORT="$port" \
  -e HTTP_BIND_ALL=1 \
  -e TRMM_AUTO_OPEN_LOGIN=0 \
  ${channel_env[@]+"${channel_env[@]}"} \
  --entrypoint dotnet \
  "$image" /app/TacticalRmmMcp.dll --channel
