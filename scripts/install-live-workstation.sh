#!/usr/bin/env bash
set -euo pipefail
umask 077

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
sdk=${DOTNET:-"$HOME/.local/share/mise/installs/dotnet/11.0.100/dotnet"}
dotnet_root=${DOTNET_ROOT:-"$HOME/.local/share/mise/dotnet-root"}
runtime_dotnet="$dotnet_root/dotnet"

install_root="$HOME/.local/opt/memory-workbench"
state_dir="$HOME/.local/share/memory-workbench/live"
unit_dir="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
container="memory-workbench-live-postgres"
volume="memory-workbench-live-postgres-data"
pg_port=5518

[[ -x "$sdk" && -x "$runtime_dotnet" ]] || {
  echo "The .NET SDK and runtime must be available before installing Memory Workbench." >&2
  exit 1
}

mkdir -p "$install_root" "$unit_dir"
mkdir -m 0700 -p "$state_dir"
chmod 0700 "$state_dir"

# Prepare dedicated live PostgreSQL container and credentials.
if [[ ! -f "$state_dir/postgres.env" ]]; then
  pg_password=$(openssl rand -hex 32)
  cat >"$state_dir/postgres.env" <<EOF
POSTGRES_USER=postgres
POSTGRES_DB=workbench
POSTGRES_PASSWORD=$pg_password
EOF
  chmod 0600 "$state_dir/postgres.env"
else
  pg_password=$(awk -F= '$1=="POSTGRES_PASSWORD"{print substr($0,index($0,"=")+1)}' "$state_dir/postgres.env")
fi

if ! docker volume inspect "$volume" >/dev/null 2>&1; then
  docker volume create "$volume" >/dev/null
fi

if ! docker container inspect "$container" >/dev/null 2>&1; then
  docker run -d \
    --name "$container" \
    --restart unless-stopped \
    -p "127.0.0.1:${pg_port}:5432" \
    --env-file "$state_dir/postgres.env" \
    -v "${volume}:/var/lib/postgresql" \
    postgres:18.3 >/dev/null
else
  docker start "$container" >/dev/null
fi

allowed_hosts=${MEMORY_WORKBENCH_ALLOWED_HOSTS:-"localhost;*.localhost;127.0.0.1;[::1]"}

cat >"$state_dir/config.env" <<EOF
ConnectionStrings__workbench=Host=127.0.0.1;Port=${pg_port};Database=workbench;Username=postgres;Password=${pg_password}
Metrics__Enabled=true
Metrics__Endpoint=http://127.0.0.1:4318/v1/metrics
SemanticCurator__Enabled=${MEMORY_WORKBENCH_CURATOR_ENABLED:-true}
SemanticCurator__Provider=${MEMORY_WORKBENCH_CURATOR_PROVIDER-agy}
SemanticCurator__AllowedProviders=${MEMORY_WORKBENCH_CURATOR_ALLOWED_PROVIDERS-agy,codex}
SemanticCurator__Executable=${MEMORY_WORKBENCH_CURATOR_EXECUTABLE:-}
SemanticCurator__Model=${MEMORY_WORKBENCH_CURATOR_MODEL:-}
SemanticCurator__TimeoutSeconds=30
ASPNETCORE_ENVIRONMENT=Production
DOTNET_ENVIRONMENT=Production
DOTNET_ROOT=${dotnet_root}
DOTNET_CLI_TELEMETRY_OPTOUT=1
AllowedHosts=${allowed_hosts}
EOF
chmod 0600 "$state_dir/config.env"

publish_app() {
  local project=$1
  local target=$2
  local staging="${target}.staging.$$"
  trap 'rm -rf "$staging"' RETURN
  "$sdk" publish "$project" -c Release -o "$staging" --nologo -p:UseAppHost=false
  rm -rf "${target}.prev"
  if [[ -d "$target" ]]; then
    mv "$target" "${target}.prev"
  fi
  mv "$staging" "$target"
  rm -rf "${target}.prev"
}

publish_app "$repo_root/src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj" "$install_root/api"

# Retire either legacy service while retaining its installation and all data.
for legacy in memory-workbench-workstation.service memory-workbench-worker.service; do
  load_state=$(systemctl --user show --property=LoadState --value "$legacy")
  if [[ "$load_state" != not-found ]]; then
    systemctl --user stop "$legacy"
  fi
  if systemctl --user is-enabled --quiet "$legacy" 2>/dev/null; then
    systemctl --user disable "$legacy"
  fi
done

cat >"$unit_dir/memory-workbench-api.service" <<EOF
[Unit]
Description=Memory Workbench API, UI, MCP, and durable background jobs
After=network.target

[Service]
Type=simple
UMask=0077
WorkingDirectory=$install_root/api
EnvironmentFile=$state_dir/config.env
ExecStartPre=/usr/bin/docker start $container
ExecStartPre=/bin/sh -c 'for i in \$(seq 1 30); do /usr/bin/docker exec $container pg_isready -h 127.0.0.1 -U postgres -d workbench && exit 0; sleep 0.5; done; exit 1'
ExecStart=$runtime_dotnet $install_root/api/MemoryWorkbench.Api.dll --urls http://127.0.0.1:5117
Restart=on-failure
RestartSec=5
TimeoutStopSec=30

[Install]
WantedBy=default.target
EOF

systemctl --user daemon-reload
systemctl --user enable memory-workbench-api.service
systemctl --user restart memory-workbench-api.service

for _ in $(seq 1 40); do
  if curl -fsS http://127.0.0.1:5117/health >/dev/null 2>&1; then
    echo "Memory Workbench API and background worker are healthy at http://127.0.0.1:5117."
    exit 0
  fi
  sleep 0.5
done

echo "Memory Workbench did not report readiness within 20s." >&2
systemctl --user --no-pager status memory-workbench-api.service >&2 || true
exit 1
