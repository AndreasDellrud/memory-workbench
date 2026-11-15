#!/usr/bin/env bash
set -euo pipefail
umask 077

# Synthetic tests must not inherit an operator's libpq authentication/service settings.
for variable in "${!PG@}"; do unset "$variable"; done

root_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
test_dir=$(mktemp -d)
container="mwb-backup-test-$(date +%s)-$$"
started=false
cleanup() {
  if [[ $started == true ]]; then docker rm -f "$container" >/dev/null; fi
  rm -rf -- "$test_dir"
}
trap cleanup EXIT
for tool in docker pg_dump pg_restore psql createdb jq; do command -v "$tool" >/dev/null; done
# This server is created solely for these synthetic fixtures; no product endpoint is discovered.
docker run --detach --rm --name "$container" -p 127.0.0.1::5432 \
  -e POSTGRES_PASSWORD=synthetic-backup-test-password postgres:18.3 >/dev/null
started=true
export PGHOST=127.0.0.1
export PGPORT
PGPORT=$(docker port "$container" 5432/tcp | sed 's/.*://')
export PGUSER=postgres PGDATABASE=postgres
export PGPASSFILE="$test_dir/pgpass"
printf '%s:%s:*:postgres:synthetic-backup-test-password\n' "$PGHOST" "$PGPORT" > "$PGPASSFILE"
ready=false
for attempt in {1..60}; do
  if psql --no-password -XAt -c 'SELECT 1' >/dev/null 2>&1; then ready=true; break; fi
  sleep 1
done
[[ $ready == true ]] || { printf 'Synthetic test server did not become ready.\n' >&2; exit 1; }
export MEMORY_WORKBENCH_BACKUP_TEST_PORT="$PGPORT"
cd "$root_dir"
mise exec dotnet@10.0.401 -- dotnet test tests/MemoryWorkbench.Persistence.Tests/MemoryWorkbench.Persistence.Tests.csproj \
  --filter FullyQualifiedName~BackupRestoreTests --verbosity minimal
