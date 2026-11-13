#!/usr/bin/env bash
set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cli_version="1.15.0"
runtime_version="1.15.3"
cli_dir="$root_dir/.tools/dapr-cli"
runtime_dir="$root_dir/.local/dapr-runtime"
download_dir="$(mktemp -d)"
trap 'rm -rf "$download_dir"' EXIT

if ! command -v docker >/dev/null || ! docker info >/dev/null 2>&1; then
  echo "Docker must be installed and running for the local Aspire/Dapr stack." >&2
  exit 1
fi

if command -v mise >/dev/null 2>&1; then
  dotnet_root="$(mise exec dotnet@10.0.401 -- printenv DOTNET_ROOT)"
else
  dotnet_executable="$(readlink -f "$(command -v dotnet)")"
  dotnet_root="$(dirname "$dotnet_executable")"
fi
if [[ ! -x "$dotnet_root/dotnet" ]]; then
  echo "Could not locate the .NET SDK host under '$dotnet_root'." >&2
  exit 1
fi
export DOTNET_ROOT="$dotnet_root"
export PATH="$cli_dir:$dotnet_root:$PATH"

if [[ ! -x "$cli_dir/dapr" ]]; then
  mkdir -p "$cli_dir"
  archive="dapr_linux_amd64.tar.gz"
  base_url="https://github.com/dapr/cli/releases/download/v${cli_version}"
  curl -fsSL "$base_url/$archive" -o "$download_dir/$archive"
  curl -fsSL "$base_url/$archive.sha256" -o "$download_dir/$archive.sha256"
  (cd "$download_dir" && sha256sum --check "$archive.sha256")
  tar -xzf "$download_dir/$archive" -C "$cli_dir" dapr
fi

if [[ ! -x "$runtime_dir/.dapr/bin/daprd" ]]; then
  mkdir -p "$runtime_dir"
  "$cli_dir/dapr" init --runtime-version "$runtime_version" --runtime-path "$runtime_dir"
fi


printf 'Local tool paths are ready. Dapr CLI %s; runtime %s.\n' "$cli_version" "$runtime_version"
