# Local committed-data backup and inspection restore

These scripts preserve committed Memory Workbench PostgreSQL data for later
inspection. They do not establish complete application or workflow recovery,
start the application, resume work, or configure a deployment. The separate
[accepted-work recovery facility](accepted-work-recovery.md) reconciles and
redispatches durably captured requests; it does not establish legacy coverage or
change this artifact's scope.

## What the artifact contains

`backup-local.sh` exports one explicitly selected database as a PostgreSQL
custom-format archive in a new private directory. `pg_dump` exports a single
database; it does not include PostgreSQL cluster-wide roles or other databases.
The archive covers committed database data, including the Memory Workbench
records and their persisted evidence, history, maintenance and verification
records, and tombstones that exist at backup time. PostgreSQL documents custom
archives as input to `pg_restore` and notes that a dump represents one database
at a consistent database snapshot. See the official
[PostgreSQL 18 `pg_dump` documentation](https://www.postgresql.org/docs/18/app-pgdump.html).

The adjacent `manifest.json` records the archive byte length and SHA-256,
`toolRevision`, PostgreSQL major version, source database name, and the fixed
scope/exclusion markers. `toolRevision` is the Git `HEAD` of the backup tool
checkout that produced the artifact. The artifact is private database content;
store it in a location with suitable access controls. Its checksum detects
corruption or mismatched files, but does not authenticate who produced it.
Restore treats the archive as trusted, operator-produced SQL. PostgreSQL warns
that restoring a dump executes code chosen by source database superusers; only
restore artifacts from a trusted operator/source
([PostgreSQL 18 `pg_restore` security warning](https://www.postgresql.org/docs/18/app-pgrestore.html)).

The artifact is explicitly limited to committed PostgreSQL data. Dapr Workflow
uses its configured state store for separate workflow inbox and history state;
these scripts do not export or inspect that store. A committed submission can
therefore coexist with queued, in-flight, acknowledged-but-unapplied, or
otherwise unrecovered workflow work. Every manifest records
`daprQueueHistoryExcluded: true`,
`acknowledgedButUnappliedWorkMayExist: true`, and
`workflowRecovery: "NotEstablished"`. These are fixed facts; no option can
claim a drained queue or complete recovery. See the version-pinned
[Dapr 1.15 workflow architecture](https://v1-15.docs.dapr.io/developing-applications/building-blocks/workflow/workflow-architecture/),
which describes workflow inbox and history as state in the configured store.

No Dapr Redis/state-store data or separately held external evidence files are
included. PostgreSQL connection credentials are not packaged, and operational
application/provider configuration files are not gathered. However, archived
source bytes and excerpts are stored in the database and may themselves contain
secrets or configuration values. The scripts do not redact or scrub database
content. The manifest marks
`applicationConfigurationFilesIncluded: false`,
`providerConfigurationFilesIncluded: false`, and
`connectionCredentialsIncluded: false`; its `sourceContentWarning` is
`"Database/source content is unredacted and may contain secrets."` The backup
reads the selected PostgreSQL database without changing it.
The scripts do not access shared Redis, stop the product, start an application,
or resume accepted work. A backup predates later corrections and deletions:
only tombstones already committed at backup time are preserved.
Restoring an older artifact will not reproduce later corrections, deletions,
or tombstones.

## Requirements and credentials

Use PostgreSQL 18 client tools and a PostgreSQL 18 server. Both scripts require
explicit loopback `PGHOST` (`127.0.0.1`, `localhost`, or `::1`), `PGPORT`, and
`PGUSER`; backup also requires explicit `PGDATABASE`. `PGHOSTADDR` and
`PGSERVICE` overrides are unsupported. Use standard libpq credentials through
an already provisioned private `PGPASSFILE`; do not put passwords in command
arguments or the artifact. The examples below contain placeholders only and do
not create credentials or enroll a source.

Restore requires the exact same tool checkout `HEAD` as the artifact's
`toolRevision`. Uncommitted changes are not recorded by that commit value.
This is only a tool-version gate: the backup does not observe which application
version was running against the source database, and `toolRevision` does not
identify or prove application or database-schema compatibility. No schema
migration or compatibility test is performed. The only supported result is
committed-data inspection in an isolated database; application activation and
cross-version recovery are not certified. The scripts also require PostgreSQL
18 rather than migrating across PostgreSQL majors.

## Create a backup

Choose the source database and artifact directory explicitly. The destination
directory must not already exist, and its parent directory must exist. Existing
directories are never overwritten. The script uses a restrictive umask for the
new artifact.

```bash
export PGHOST=127.0.0.1
export PGPORT=5432
export PGUSER=YOUR_LOCAL_POSTGRES_ROLE
export PGDATABASE=YOUR_MEMORY_WORKBENCH_DATABASE
export PGPASSFILE=/path/to/already-provisioned/private-pgpass

./scripts/backup-local.sh /private/path/new/mwb-backup-YYYYMMDD
```

Use values for a database you are authorized to read. A successful command
means the database archive and manifest were written; it does not mean workflow
queues are drained, pending work is recoverable, or an application is ready to
resume.

## Restore to an isolated inspection database

Select an authorized local PostgreSQL 18 inspection server. The destination
must be a new name matching `mwb_inspect_[a-z0-9_]+` and PostgreSQL's 63-byte
identifier limit. It must differ from the manifest's source database and must
not already exist. The script validates the manifest fields, archive byte
length, SHA-256 and PostgreSQL archive listing before creating the destination
from `template0`. It then runs `pg_restore` with one transaction,
`--no-owner`, and `--no-acl`; it does not use `--clean`, overwrite a database,
or activate the restored records. PostgreSQL documents that
`--single-transaction` applies all restore commands atomically inside the
database, and `--no-owner`/`--no-acl` omit ownership and access grants
([PostgreSQL 18 `pg_restore` options](https://www.postgresql.org/docs/18/app-pgrestore.html)).

```bash
export PGHOST=127.0.0.1
export PGPORT=5432
export PGUSER=YOUR_LOCAL_POSTGRES_ROLE
export PGPASSFILE=/path/to/already-provisioned/private-pgpass
unset PGDATABASE

./scripts/restore-local.sh /private/path/to/mwb-backup-YYYYMMDD mwb_inspect_example_20261115
```

The script never starts Memory Workbench or Dapr. A failed restore may leave a
newly created empty inspection database; the transactional restore prevents a
partial set of restored objects, but the database creation itself precedes the
restore. Inspect the result before any separately authorized cleanup. Do not
point a running application at this database, connect it to shared Redis, or
resume workflows from it.

## Recovery boundary

Treat the restored database as inspection data only. It is not a ready-to-run
application, a full backup, proof of workflow completion, or a source of
credentials. Do not overwrite the product database or automatically resume any
work. The separate [accepted-work recovery facility](accepted-work-recovery.md)
can reconcile captured request intents in an authorized running environment; this
inspection restore does not invoke it, establish legacy coverage or certify full
acknowledged-work recovery.
