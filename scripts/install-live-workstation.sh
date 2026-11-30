#!/usr/bin/env bash
set -euo pipefail
umask 077

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
sdk=${DOTNET:-"$HOME/.local/share/mise/installs/dotnet/11.0.100/dotnet"}
dotnet_root=${DOTNET_ROOT:-"$HOME/.local/share/mise/dotnet-root"}
runtime_dotnet="$dotnet_root/dotnet"

dapr_cli="$repo_root/.tools/dapr-cli/dapr"
dapr_runtime="$repo_root/.local/dapr-runtime"
dapr_components="$dapr_runtime/.dapr/components"
dapr_config="$dapr_runtime/.dapr/config.yaml"

install_root="$HOME/.local/opt/memory-workbench"
state_dir="$HOME/.local/share/memory-workbench/live"
unit_dir="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
container="memory-workbench-live-postgres"
volume="memory-workbench-live-postgres-data"
pg_port=5518

[[ -x "$dapr_cli" && -x "$dapr_runtime/.dapr/bin/daprd" ]] || {
  echo "Local Dapr tools missing; run scripts/setup-local.sh first." >&2
  exit 1
}

mkdir -p "$install_root" "$unit_dir"
mkdir -m 0700 -p "$state_dir"
chmod 0700 "$state_dir"

# Retire the synthetic read-only service from port 5117 (its data stays untouched for rollback).
if systemctl --user is-active --quiet memory-workbench-workstation.service 2>/dev/null; then
  systemctl --user stop memory-workbench-workstation.service
fi
if systemctl --user is-enabled --quiet memory-workbench-workstation.service 2>/dev/null; then
  systemctl --user disable memory-workbench-workstation.service
fi

# Ensure Dapr infrastructure containers are up.
for infra in dapr_redis dapr_placement dapr_scheduler; do
  if docker container inspect "$infra" >/dev/null 2>&1; then
    docker start "$infra" >/dev/null
  fi
done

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

for _ in $(seq 1 30); do
  if docker exec "$container" pg_isready -h 127.0.0.1 -U postgres -d workbench >/dev/null 2>&1; then
    break
  fi
  sleep 0.5
done

cat >"$state_dir/config.env" <<EOF
ConnectionStrings__workbench=Host=127.0.0.1;Port=${pg_port};Database=workbench;Username=postgres;Password=${pg_password}
Metrics__Enabled=true
Metrics__Endpoint=http://127.0.0.1:4318/v1/metrics
ASPNETCORE_ENVIRONMENT=Production
DOTNET_ENVIRONMENT=Production
DOTNET_ROOT=${dotnet_root}
DOTNET_CLI_TELEMETRY_OPTOUT=1
AllowedHosts=localhost;127.0.0.1;[::1]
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

publish_app "$repo_root/src/MemoryWorkbench.Worker/MemoryWorkbench.Worker.csproj" "$install_root/worker"
publish_app "$repo_root/src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj" "$install_root/api"

cat >"$unit_dir/memory-workbench-worker.service" <<EOF
[Unit]
Description=Memory Workbench Dapr Workflow Worker
After=network.target

[Service]
Type=simple
UMask=0077
WorkingDirectory=$install_root/worker
EnvironmentFile=$state_dir/config.env
ExecStartPre=/usr/bin/docker start $container dapr_redis dapr_placement dapr_scheduler
ExecStartPre=/bin/sh -c 'for i in \$(seq 1 20); do /usr/bin/docker exec $container pg_isready -h 127.0.0.1 -U postgres -d workbench && exit 0; sleep 0.5; done; exit 1'
ExecStart=$dapr_cli run --app-id memory-workbench-worker --app-port 5118 --dapr-http-port 3518 --dapr-grpc-port 50018 --runtime-path $dapr_runtime --resources-path $dapr_components --config $dapr_config -- $runtime_dotnet $install_root/worker/MemoryWorkbench.Worker.dll --urls http://127.0.0.1:5118
Restart=on-failure
RestartSec=5
TimeoutStopSec=30

[Install]
WantedBy=default.target
EOF

cat >"$unit_dir/memory-workbench-api.service" <<EOF
[Unit]
Description=Memory Workbench Full API, Web UI, and MCP
After=memory-workbench-worker.service
Wants=memory-workbench-worker.service

[Service]
Type=simple
UMask=0077
WorkingDirectory=$install_root/api
EnvironmentFile=$state_dir/config.env
ExecStartPre=/usr/bin/docker start $container dapr_redis dapr_placement dapr_scheduler
ExecStart=$dapr_cli run --app-id memory-workbench-api --app-port 5117 --dapr-http-port 3517 --dapr-grpc-port 50017 --runtime-path $dapr_runtime --resources-path $dapr_components --config $dapr_config -- $runtime_dotnet $install_root/api/MemoryWorkbench.Api.dll --urls http://127.0.0.1:5117
Restart=on-failure
RestartSec=5
TimeoutStopSec=30

[Install]
WantedBy=default.target
EOF

systemctl --user daemon-reload
systemctl --user enable --now memory-workbench-worker.service memory-workbench-api.service
systemctl --user restart memory-workbench-worker.service memory-workbench-api.service

for _ in $(seq 1 40); do
  if curl -fsS http://127.0.0.1:5117/health >/dev/null 2>&1 && curl -fsS http://127.0.0.1:5118/health >/dev/null 2>&1; then
    echo "Memory Workbench API (http://127.0.0.1:5117) and Worker (http://127.0.0.1:5118) are healthy!"
    exit 0
  fi
  sleep 0.5
done

echo "Services started but health endpoints did not respond within 20s:" >&2
systemctl --user --no-pager status memory-workbench-worker.service memory-workbench-api.service >&2 || true
exit 1
