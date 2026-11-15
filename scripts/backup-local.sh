#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() { printf '%s\n' "$*" >&2; exit 1; }
if [[ ${1:-} == --help ]]; then
  cat <<'HELP'
Usage: backup-local.sh NEW_ARTIFACT_DIRECTORY
Requires explicit PGHOST (loopback), PGPORT, PGUSER, PGDATABASE and PostgreSQL 18 tools.
Use standard libpq credentials, preferably PGPASSFILE; connection credentials are not added.
Writes a whole-database custom dump and manifest.json. Existing directories are refused.
Success means committed database artifact only. Dapr queues/history are excluded;
acknowledged-but-unapplied work may exist. Workflow recovery is NOT established.
The artifact contains private database content. It is trusted operator-generated SQL,
not authenticated by its checksum. Original source content is unredacted and may
contain secrets. Operational application/provider configuration files are excluded.
toolRevision identifies this producer checkout, not the serving app or database schema.
HELP
  exit 0
fi
[[ $# == 1 && -n $1 && $1 != -* ]] || fail 'Expected one new artifact directory; see --help.'
for tool in pg_dump psql jq sha256sum stat git; do
  command -v "$tool" >/dev/null || fail "Required tool unavailable: $tool"
done
[[ ${PGHOST:-} == 127.0.0.1 || ${PGHOST:-} == localhost || ${PGHOST:-} == ::1 ]] || fail 'Set PGHOST explicitly to a loopback host.'
[[ ${PGPORT:-} =~ ^[0-9]+$ && ${PGUSER:-} =~ ^[a-zA-Z_][a-zA-Z0-9_]*$ && ${PGDATABASE:-} =~ ^[a-zA-Z_][a-zA-Z0-9_]*$ ]] || fail 'Set explicit PGPORT, PGUSER and simple PGDATABASE identifiers.'
[[ -z ${PGHOSTADDR:-} && -z ${PGSERVICE:-} ]] || fail 'PGHOSTADDR and PGSERVICE overrides are unsupported.'
export PGCONNECT_TIMEOUT=5
connection=(--host="$PGHOST" --port="$PGPORT" --username="$PGUSER" --no-password --dbname="$PGDATABASE")
[[ $(pg_dump --version) =~ \ 18\. ]] || fail 'PostgreSQL 18 pg_dump is required.'
server_version=$(psql "${connection[@]}" -XAt --set=ON_ERROR_STOP=1 -c 'SHOW server_version_num')
[[ $server_version =~ ^18[0-9]{4}$ ]] || fail 'Only PostgreSQL 18 source databases are supported.'
[[ $(psql "${connection[@]}" -XAt --set=ON_ERROR_STOP=1 -c "SELECT EXISTS (SELECT FROM pg_namespace WHERE nspname = 'memory_workbench')") == t ]] || fail 'Selected source has no memory_workbench schema.'
root_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
revision=$(git -C "$root_dir" rev-parse HEAD)
artifact=$1
mkdir -- "$artifact" || fail 'Artifact directory must not already exist and its parent must exist.'
complete=false
cleanup() {
  if [[ $complete != true ]]; then
    rm -f -- "$artifact/database.dump" "$artifact/manifest.json.tmp"
    rmdir -- "$artifact" 2>/dev/null || true
  fi
}
trap cleanup EXIT
pg_dump "${connection[@]}" --format=custom --no-owner --no-acl --file="$artifact/database.dump"
digest=$(sha256sum < "$artifact/database.dump")
digest=${digest%% *}
size=$(stat -c %s -- "$artifact/database.dump")
jq -n --arg revision "$revision" --arg database "$PGDATABASE" --arg hash "$digest" \
  --arg created "$(date -u +%Y-%m-%dT%H:%M:%SZ)" --argjson bytes "$size" \
  '{format:"memory-workbench-committed-data-v1", toolRevision:$revision,
    postgresMajor:18, sourceDatabase:$database, createdAtUtc:$created,
    archive:{file:"database.dump", sha256:$hash, bytes:$bytes},
    scope:"CommittedDatabaseDataOnly", daprQueueHistoryExcluded:true,
    acknowledgedButUnappliedWorkMayExist:true, workflowRecovery:"NotEstablished",
    applicationConfigurationFilesIncluded:false, providerConfigurationFilesIncluded:false, connectionCredentialsIncluded:false,
    sourceContentWarning:"Database/source content is unredacted and may contain secrets.",
    pointInTimeWarning:"Later corrections and deletions are not applied to this older artifact.",
    recoveryWarning:"Inspection data only; no application execution continuity or readiness is established."}' \
  > "$artifact/manifest.json.tmp"
mv -f -- "$artifact/manifest.json.tmp" "$artifact/manifest.json"
complete=true
printf '%s\n' 'Committed database artifact written. Dapr queues/history excluded; workflowRecovery=NotEstablished.'
