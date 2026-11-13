#!/usr/bin/env bash
set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
"$root_dir/scripts/setup-local.sh"
if command -v mise >/dev/null 2>&1; then
  dotnet_root="$(mise exec dotnet@10.0.401 -- printenv DOTNET_ROOT)"
else
  dotnet_root="$(dirname "$(readlink -f "$(command -v dotnet)")")"
fi
export DOTNET_ROOT="$dotnet_root"
export DOTNET_HOST_PATH="$dotnet_root/dotnet"
export PATH="$root_dir/.tools/dapr-cli:$dotnet_root:$PATH"
"$dotnet_root/dotnet" build "$root_dir/MemoryWorkbench.slnx"
exec "$dotnet_root/dotnet" "$root_dir/src/MemoryWorkbench.AppHost/bin/Debug/net10.0/MemoryWorkbench.AppHost.dll"
