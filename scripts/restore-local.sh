#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() { printf '%s\n' "$*" >&2; exit 1; }
if [[ ${1:-} == --help ]]; then
  cat <<'HELP'
Usage: restore-local.sh ARTIFACT_DIRECTORY NEW_INSPECTION_DATABASE
Requires explicit PGHOST (loopback), PGPORT, PGUSER and PostgreSQL 18 tools.
NEW_INSPECTION_DATABASE must start with mwb_inspect_ and must not already exist.
Use standard libpq credentials, preferably PGPASSFILE. Restore accepts only trusted
operator-generated SQL artifacts from the same producer tool checkout and PostgreSQL 18.
Checksum validates integrity, not authenticity. A failed restore may leave a newly
created empty database; existing databases are never overwritten or cleaned.
Success means inspection data restored, NOT ready to resume. No application starts,
Dapr queue/history recovery, connection credentials, or operational configuration files.
Preserved database/source content is unredacted and may contain secrets.
toolRevision does not verify the serving application's identity or database schema provenance.
Older artifacts do not contain later corrections/deletions. See manifest warnings.
HELP
  exit 0
fi
[[ $# == 2 && -n $1 && $1 != -* && $2 =~ ^mwb_inspect_[a-z0-9_]+$ && ${#2} -le 63 ]] || fail 'Expected artifact directory and new mwb_inspect_* database; see --help.'
for tool in pg_restore psql createdb jq sha256sum stat git; do
  command -v "$tool" >/dev/null || fail "Required tool unavailable: $tool"
done
[[ ${PGHOST:-} == 127.0.0.1 || ${PGHOST:-} == localhost || ${PGHOST:-} == ::1 ]] || fail 'Set PGHOST explicitly to a loopback host.'
[[ ${PGPORT:-} =~ ^[0-9]+$ && ${PGUSER:-} =~ ^[a-zA-Z_][a-zA-Z0-9_]*$ ]] || fail 'Set explicit PGPORT and PGUSER.'
[[ -z ${PGHOSTADDR:-} && -z ${PGSERVICE:-} ]] || fail 'PGHOSTADDR and PGSERVICE overrides are unsupported.'
export PGCONNECT_TIMEOUT=5
artifact=$1
destination=$2
[[ -d $artifact && ! -L $artifact && -f $artifact/manifest.json && ! -L $artifact/manifest.json \
  && -f $artifact/database.dump && ! -L $artifact/database.dump ]] || fail 'Artifact requires regular manifest.json and database.dump files.'
[[ $(stat -c %s -- "$artifact/manifest.json") -le 65536 ]] || fail 'Manifest exceeds the supported size.'
jq -e 'type == "object" and .format == "memory-workbench-committed-data-v1"
  and .postgresMajor == 18 and .scope == "CommittedDatabaseDataOnly"
  and .daprQueueHistoryExcluded == true and .acknowledgedButUnappliedWorkMayExist == true
  and .workflowRecovery == "NotEstablished" and .applicationConfigurationFilesIncluded == false
  and .providerConfigurationFilesIncluded == false and .connectionCredentialsIncluded == false
  and .sourceContentWarning == "Database/source content is unredacted and may contain secrets."
  and .pointInTimeWarning == "Later corrections and deletions are not applied to this older artifact."
  and .recoveryWarning == "Inspection data only; no application execution continuity or readiness is established."
  and (.sourceDatabase | type == "string") and (.toolRevision | test("^[0-9a-f]{40}$"))
  and .archive.file == "database.dump" and (.archive.sha256 | test("^[0-9a-f]{64}$"))
  and (.archive.bytes | type == "number" and . > 0 and floor == .)' "$artifact/manifest.json" >/dev/null \
  || fail 'Unsupported, incomplete or mislabeled committed-data manifest.'
[[ $destination != "$(jq -r .sourceDatabase "$artifact/manifest.json")" ]] || fail 'Inspection destination must differ from the source database.'
root_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
[[ $(jq -r .toolRevision "$artifact/manifest.json") == "$(git -C "$root_dir" rev-parse HEAD)" ]] || fail 'Artifact requires its producer tool checkout; no application/schema compatibility is inferred.'
[[ $(pg_restore --version) =~ \ 18\. && $(createdb --version) =~ \ 18\. ]] || fail 'PostgreSQL 18 restore/create tools are required.'
[[ $(stat -c %s -- "$artifact/database.dump") == "$(jq -r .archive.bytes "$artifact/manifest.json")" ]] || fail 'Archive byte length does not match manifest.'
digest=$(sha256sum < "$artifact/database.dump")
[[ ${digest%% *} == "$(jq -r .archive.sha256 "$artifact/manifest.json")" ]] || fail 'Archive checksum does not match manifest.'
pg_restore --list "$artifact/database.dump" >/dev/null
connection=(--host="$PGHOST" --port="$PGPORT" --username="$PGUSER" --no-password)
server_version=$(psql "${connection[@]}" --dbname=postgres -XAt --set=ON_ERROR_STOP=1 -c 'SHOW server_version_num')
[[ $server_version =~ ^18[0-9]{4}$ ]] || fail 'Only PostgreSQL 18 inspection servers are supported.'
# CREATE DATABASE is the atomic no-overwrite gate, even if another operator races us.
createdb "${connection[@]}" --maintenance-db=postgres --template=template0 -- "$destination"
pg_restore "${connection[@]}" --dbname="$destination" --single-transaction --exit-on-error \
  --no-owner --no-acl "$artifact/database.dump"
printf '%s\n' 'Committed database inspection restore succeeded. No app was started; workflowRecovery=NotEstablished.'
