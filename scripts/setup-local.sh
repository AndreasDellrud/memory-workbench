#!/usr/bin/env bash
set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root_dir"

if ! command -v docker >/dev/null || ! docker info >/dev/null 2>&1; then
  echo "Docker must be installed and running for local PostgreSQL." >&2
  exit 1
fi

if command -v mise >/dev/null 2>&1; then
  mise exec dotnet@11.0.100 -- dotnet --version
else
  dotnet --version
fi
