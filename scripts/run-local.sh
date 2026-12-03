#!/usr/bin/env bash
set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root_dir"
disposable=false
if [[ "${1:-}" == "--disposable" && $# == 1 ]]; then
  disposable=true
  export Disposable__Enabled=true
  if [[ -z "${Disposable__PostgresPassword:-}" ]]; then
    printf 'Disposable mode requires Disposable__PostgresPassword.
' >&2
    exit 1
  fi
elif [[ $# != 0 ]]; then
  printf 'Usage: %s [--disposable]\n' "$0" >&2
  exit 1
fi
"$root_dir/scripts/setup-local.sh"
if command -v mise >/dev/null 2>&1; then
  dotnet_root="$(mise exec dotnet@11.0.100 -- printenv DOTNET_ROOT)"
else
  dotnet_root="$(dirname "$(readlink -f "$(command -v dotnet)")")"
fi
export DOTNET_ROOT="$dotnet_root"
export DOTNET_HOST_PATH="$dotnet_root/dotnet"
export PATH="$dotnet_root:$PATH"
apphost_project="$root_dir/src/MemoryWorkbench.AppHost/MemoryWorkbench.AppHost.csproj"
if $disposable; then
  postgres_password="${Disposable__PostgresPassword}"
else
  postgres_password="$("$dotnet_root/dotnet" user-secrets list --project "$apphost_project" \
    | awk -F' = ' '$1 == "Parameters:postgres-password" { print substr($0, index($0, " = ") + 3) }')"
  if [[ -z "$postgres_password" ]]; then
    if ! command -v openssl >/dev/null 2>&1; then
      printf 'OpenSSL is required to create the local PostgreSQL password.\n' >&2
      exit 1
    fi
    postgres_password="$(openssl rand -hex 32)"
    "$dotnet_root/dotnet" user-secrets set --project "$apphost_project" \
      "Parameters:postgres-password" "$postgres_password" >/dev/null
  fi
fi
"$dotnet_root/dotnet" build "$root_dir/MemoryWorkbench.slnx"
exec env "Parameters__postgres-password=$postgres_password" \
  "$dotnet_root/dotnet" "$root_dir/src/MemoryWorkbench.AppHost/bin/Debug/net11.0/MemoryWorkbench.AppHost.dll"
