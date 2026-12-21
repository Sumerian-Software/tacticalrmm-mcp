# shellcheck shell=bash disable=SC2154
# Sourced by the local Docker scripts: exports this project's dotnet user-secrets, which the container can't
# read, without overriding variables already set in the shell. secrets_env passes them to docker run.
secrets_id="$(sed -n 's:.*<UserSecretsId>\(.*\)</UserSecretsId>.*:\1:p' "$root/TacticalRmmMcp.csproj")"
if [[ -n "${APPDATA:-}" ]]; then
  secrets_file="$APPDATA/Microsoft/UserSecrets/$secrets_id/secrets.json"
else
  secrets_file="$HOME/.microsoft/usersecrets/$secrets_id/secrets.json"
fi
secrets_env=()
if [[ -f "$secrets_file" ]]; then
  command -v jq >/dev/null || { echo "jq is required to read $secrets_file" >&2; exit 1; }
  while IFS= read -r -d '' key && IFS= read -r -d '' value; do
    [[ "$key" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || continue
    [[ -n "${!key+x}" ]] || export "$key=$value"
    secrets_env+=(-e "$key")
  done < <(jq -j 'to_entries[] | "\(.key)\u0000\(.value | tostring)\u0000"' "$secrets_file")
fi
