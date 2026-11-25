#!/usr/bin/env bash
# Fixed, synthetic workstation profile. Installation and lifecycle are operator actions.
set -euo pipefail
umask 077

repository="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
profile="$HOME/.local/share/memory-workbench/workstation"
unit=memory-workbench-workstation.service
unit_file="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user/$unit"
container=memory-workbench-workstation-postgres
volume=memory-workbench-workstation-postgres-data
label=workstation-synthetic-v1
project=memory-workbench-workstation-synthetic
source_id=workstation-bootstrap-v1

die() { printf '%s\n' "$*" >&2; exit 1; }

require_tools() {
  for tool in systemctl sha256sum stat; do
    command -v "$tool" >/dev/null || die "Required command missing: $tool"
  done
  [[ "$(id -u)" != 0 ]] || die 'Run as the owning desktop user, not root.'
  # Unit/environment paths below deliberately support ordinary workstation paths only.
  [[ "$profile" =~ ^/[a-zA-Z0-9_./-]+$ && "$unit_file" =~ ^/[a-zA-Z0-9_./-]+$ ]] || die 'Unsupported profile/config path.'
  systemctl --user show-environment >/dev/null || die 'The user service manager is unavailable.'
}

require_docker() {
  command -v docker >/dev/null || die 'Docker command is unavailable.'
  docker info >/dev/null 2>&1 || die 'Docker is unavailable; database lifecycle not verified.'
}

port_free() {
  command -v ss >/dev/null || die 'Required port inspection command missing: ss'
  [[ -z "$(ss -H -ltn "sport = :$1")" ]] || die "Loopback service port $1 is already in use."
}

verify_profile() {
  [[ -d "$profile" && ! -L "$profile" && "$(stat -c %a "$profile")" == 700 && -f "$profile/revision" ]] || die 'No installed workstation profile.'
  [[ "$(cat "$profile/revision")" =~ ^[0-9a-f]{40}$ ]] || die 'Invalid installed revision.'
  [[ -f "$unit_file" && ! -L "$unit_file" ]] || die 'The owned service unit is missing or replaced.'
  (cd "$profile" && sha256sum --check --status installed.sha256) || die 'Installed binary/unit identity changed; refusing lifecycle action.'
}

verify_private_files() {
  for file in config.env postgres.env token; do
    [[ -f "$profile/$file" && ! -L "$profile/$file" && "$(stat -c %a "$profile/$file")" == 600 ]] || die "Missing or non-private profile file: $file"
  done
}

verify_database() {
  [[ "$(docker inspect --format '{{index .Config.Labels "mwb.profile"}}' "$container")" == "$label" ]] || die 'Container ownership mismatch.'
  [[ "$(docker volume inspect --format '{{index .Labels "mwb.profile"}}' "$volume")" == "$label" ]] || die 'Volume ownership mismatch.'
  [[ "$(docker inspect --format '{{.Config.Image}}' "$container")" == postgres:18.3 ]] || die 'Container image mismatch.'
  [[ "$(docker inspect --format '{{(index (index .HostConfig.PortBindings "5432/tcp") 0).HostIp}}:{{(index (index .HostConfig.PortBindings "5432/tcp") 0).HostPort}}' "$container")" == 127.0.0.1:5517 ]] || die 'Container loopback binding mismatch.'
  [[ "$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/var/lib/postgresql"}}{{.Name}}{{end}}{{end}}' "$container")" == "$volume" ]] || die 'Container data volume mismatch.'
}

render_unit() {
  cat <<UNIT
[Unit]
Description=Memory Workbench synthetic scoped MCP
StartLimitIntervalSec=60
StartLimitBurst=12

[Service]
Type=exec
WorkingDirectory=$release
EnvironmentFile=$profile/config.env
Environment=DOTNET_ROOT=$dotnet_root
ExecStartPre=/usr/bin/docker start $container
ExecStartPre=/usr/bin/docker exec $container pg_isready -h 127.0.0.1 -U postgres -d workbench
ExecStart=$dotnet_path $release/MemoryWorkbench.Api.dll --CompanionAccess:Mode=Restricted --urls http://127.0.0.1:5117
Restart=on-failure
RestartSec=5
TimeoutStartSec=60
TimeoutStopSec=30
UMask=0077

[Install]
WantedBy=default.target
UNIT
}

install_profile() {
  for tool in dotnet git openssl readlink find sort xargs; do
    command -v "$tool" >/dev/null || die "Required install command missing: $tool"
  done
  [[ ! -e "$profile" && ! -L "$profile" && ! -e "$unit_file" && ! -L "$unit_file" ]] || die 'Profile or unit already exists; installation never overwrites or rotates it.'
  [[ "$(systemctl --user show "$unit" --property LoadState --value)" == not-found ]] || die 'A service with this name is already registered.'
  ! docker container inspect "$container" >/dev/null 2>&1 || die 'Container name already exists; preserving it.'
  ! docker volume inspect "$volume" >/dev/null 2>&1 || die 'Data volume already exists; preserving it.'
  port_free 5117
  port_free 5517
  [[ -z "$(git -C "$repository" status --porcelain)" ]] || die 'Commit and validate the project-owned changes before installation.'
  local revision dotnet_path dotnet_root selected_sdk release password token digest
  revision="$(git -C "$repository" rev-parse HEAD)"
  dotnet_path="$(readlink -f "$(command -v dotnet)")"
  dotnet_root="$(dirname "$dotnet_path")"
  [[ "$dotnet_path" =~ ^/[a-zA-Z0-9_./-]+$ ]] || die 'Unsupported dotnet executable path.'
  # Let global.json own SDK selection, including its patch roll-forward policy.
  if ! selected_sdk="$(cd "$repository" && "$dotnet_path" --version)"; then
    die 'No installed SDK satisfies the repository global.json policy.'
  fi

  mkdir -p "$(dirname "$profile")"
  mkdir "$profile"
  # On failure retain the private partial profile/resources for inspection; never erase state.
  trap 'printf "Installation incomplete; inspect the private workstation profile. Nothing was automatically deleted.\n" >&2' ERR
  release="$profile/releases/$revision"
  mkdir -p "$release"
  (cd "$repository" && "$dotnet_path" publish src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj --configuration Release --self-contained false --output "$release")
  [[ "$(git -C "$repository" rev-parse HEAD)" == "$revision" && -z "$(git -C "$repository" status --porcelain)" ]] || die 'Source changed during publication; partial installation retained.'
  printf '%s\n' "$revision" > "$profile/revision"
  printf '%s\n' "$selected_sdk" > "$profile/sdk-version"
  password="$(openssl rand -hex 32)"
  token="$(openssl rand -hex 32)"
  digest="$(printf '%s' "$token" | sha256sum)"
  digest="${digest%% *}"
  printf '%s' "$token" > "$profile/token"
  printf 'POSTGRES_DB=workbench\nPOSTGRES_PASSWORD=%s\n' "$password" > "$profile/postgres.env"
  cat > "$profile/config.env" <<CONFIG
ConnectionStrings__workbench="Host=127.0.0.1;Port=5517;Database=workbench;Username=postgres;Password=$password;Timeout=5;Command Timeout=15"
CompanionAccess__Mode=Restricted
CompanionAccess__Grants__0__Caller=codex-workstation
CompanionAccess__Grants__0__Project=$project
CompanionAccess__Grants__0__SourceIds__0=$source_id
CompanionAccess__Grants__0__ReadOnlyMcp=true
CompanionAccess__Grants__0__TokenSha256=$digest
Metrics__Enabled=true
Metrics__Endpoint=http://127.0.0.1:4318/v1/metrics
DAPR_HTTP_ENDPOINT=http://127.0.0.1:1
DAPR_GRPC_ENDPOINT=http://127.0.0.1:1
ASPNETCORE_ENVIRONMENT=Production
DOTNET_ENVIRONMENT=Production
AllowedHosts="localhost;127.0.0.1;[::1]"
CONFIG
  unset password token digest
  chmod 600 "$profile/token" "$profile/config.env" "$profile/postgres.env"
  docker volume create --label "mwb.profile=$label" "$volume" >/dev/null
  docker create --name "$container" --label "mwb.profile=$label" --label "mwb.revision=$revision" \
    --restart=no --env-file "$profile/postgres.env" --publish 127.0.0.1:5517:5432 \
    --mount "type=volume,source=$volume,target=/var/lib/postgresql" postgres:18.3 >/dev/null
  mkdir -p "$(dirname "$unit_file")"
  (set -o noclobber; render_unit > "$unit_file")
  chmod 600 "$unit_file"
  find "$release" -type f -print0 | sort -z | xargs -0 sha256sum > "$profile/installed.sha256"
  sha256sum "$unit_file" >> "$profile/installed.sha256"
  if command -v systemd-analyze >/dev/null; then systemd-analyze --user verify "$unit_file"; fi
  systemctl --user daemon-reload
  trap - ERR
  printf 'Installed stopped synthetic profile at %s\nRevision: %s\nResolved SDK: %s\nCredential file reference: %s/token\nRun start explicitly to enable the user unit.\n' "$profile" "$revision" "$selected_sdk" "$profile"
}

main() {
  [[ $# == 1 ]] || die 'Usage: workstation-profile.sh install|start|status|stop'
  case "$1" in install|start|status|stop) ;; *) die 'Usage: workstation-profile.sh install|start|status|stop' ;; esac
  require_tools
  case "$1" in
    install) require_docker; install_profile ;;
    start)
      verify_profile
      verify_private_files
      require_docker
      verify_database
      if ! systemctl --user is-active --quiet "$unit"; then port_free 5117; fi
      if [[ "$(docker inspect --format '{{.State.Running}}' "$container")" != true ]]; then port_free 5517; fi
      systemctl --user enable --now "$unit"
      printf 'User unit enabled/started; API readiness still requires an authenticated protocol check.\n'
      ;;
    status)
      verify_profile
      require_docker
      verify_database
      printf 'Revision: %s\nResolved SDK: %s\nUnit enabled: ' "$(cat "$profile/revision")" "$(cat "$profile/sdk-version")"
      systemctl --user is-enabled "$unit" || true
      printf 'Unit state: '
      systemctl --user is-active "$unit" || true
      printf 'Owned database state: '
      docker inspect --format '{{.State.Status}}' "$container"
      ;;
    stop)
      verify_profile
      systemctl --user disable --now "$unit"
      printf 'Owned API unit disabled/stopped.\n'
      if ! command -v docker >/dev/null || ! docker info >/dev/null 2>&1; then
        die 'Partial shutdown: API is disabled/stopped; database shutdown could not be verified because Docker is unavailable. Data preserved.'
      fi
      verify_database
      if ! docker stop --time 30 "$container" >/dev/null; then
        die 'Partial shutdown: API is disabled/stopped; owned database stop failed. Inspect its state before retrying.'
      fi
      printf 'Owned database stopped; data, credentials and releases preserved.\n'
      ;;
  esac
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then main "$@"; fi
