# First milestone experiment record

## Scope and owner correction

Andreas clarified that Aspire, Dapr, and Marten are required experiment
objectives. A proposed single-app SQLite substitution was not approved. The
implementation and this validation retain the distributed stack. This correction
was made before milestone acceptance; no SQLite implementation was introduced.
Wolverine remains optional and is omitted because Dapr Workflow owns the ingestion
and review lifecycle.

The product is a local evidence workbench, not a general transcript-understanding
system. The only accepted format is the synthetic
`memory-workbench-synthetic-session-v1` JSON fixture. It archives original bytes,
extracts one candidate per source record, provides explicit human review, and
returns reviewed findings and a proposed handoff with source links. Source text is
never executed or promoted to active agent instructions. The app does not write to
Codex memory, Beads, global skills, or unrelated project files.

## Architecture and compatibility

- Aspire 13.6.5 hosts PostgreSQL, the API and processing worker.
- Dapr CLI 1.15.0 and runtime 1.15.3 host a durable Dapr Workflow.
- Marten 9.59.0 persists the source archive, ingestion state, candidates and
  review history in PostgreSQL.
- Dapr's local Redis component created by `dapr init` persists workflow state.
- .NET SDK 10.0.401 is pinned in `global.json`; `scripts/run-local.sh` builds the
  solution and starts the AppHost with the selected SDK.

The Aspire Dapr integration compiles and runs with these pins. Two local
environment issues were resolved rather than dropping the experiment stack:

1. `/usr/bin/dotnet` has no SDK, although the SDK is installed under `mise`. The
   Aspire CLI cannot discover/build this AppHost using the system `dotnet`. The
   run script sets `DOTNET_ROOT`, `DOTNET_HOST_PATH`, and `PATH` and starts the
   built AppHost DLL directly. The Aspire CLI can still control the live resource
   graph when those variables are set explicitly.
2. Aspire's Redis container requires TLS and a generated password. The Dapr
   component integration did not resolve that generated secret in this local
   setup. The worker therefore uses Dapr's initialized local Redis state store,
   whose component is provisioned by `dapr init`, instead of a second Aspire
   Redis instance. This preserves Dapr Workflow and the Aspire/Marten boundary
   without adding a custom secret bridge for the first milestone.

PostgreSQL data and Dapr Redis workflow state persist across worker restarts.
The first milestone did not configure a project PostgreSQL data volume, so a
full AppHost restart could discard catalogue records while Redis retained
workflow state. The follow-up below repairs that lifecycle gap. These local
defaults are for experimentation, not production.

## Acceptance evidence

Run on 2026-11-13. Source was only the provided synthetic fixture. The SHA-256 of
its exact bytes is
`72e74b36f1d1aa46b4fd37a9e38bc572b76cbc58178467b5270e47b53a3669e7`.

Automated check:

- `mise exec dotnet@10.0.401 -- dotnet test tests/MemoryWorkbench.Core.Tests/MemoryWorkbench.Core.Tests.csproj --no-restore`
  passed: 7 passed, 0 failed.
- The tests cover fixture contract validation, candidate categorization and
  correction links, mail/pause/handoff boundaries, unsupported and malformed
  inputs, and missing references.

Live local runtime checks, separately from automated tests:

- `GET /health` returned ready; `GET /api/dashboard` returned the initial empty
  catalogue.
- Uploading the fixture returned 202. Uploading the same file again returned
  `duplicate: true` and the same archive/workflow IDs. The original endpoint
  returned bytes matching the source file exactly.
- The Dapr workflow reached `AwaitingReview` with 10 candidates. Aspire CLI
  reported `worker` restarted successfully. After that interruption, the
  ingestion remained `AwaitingReview`, all 10 candidates remained available and
  the workflow remained `Running`.
- All 10 explicit review decisions returned 200 and queued workflow
  notifications. The workflow reached `Completed`; ingestion status became
  `Reviewed`; the findings endpoint returned 8 accepted candidates.
- Correction `r4` links to and supersedes the earlier success claim `r2`, while
  retaining the original source record and the failed test record `r3`.
- The handoff keeps mail delivery separate from receipt, acknowledgment and
  accepted ownership; leaves the owner pause in force; preserves the open
  question; scopes claims to `fixture-project` and the source revision; and
  labels documentation separately from tested behavior. It remains proposed,
  not accepted as a successor handoff.
- Uploading malformed JSON produced an inspectable `Failed` status and workflow
  error with parser context; the malformed bytes remained retrievable unchanged.
- Candidate `r9` is marked `UntrustedText`. The UI inserts source fields as text
  content, not markup. Source instructions do not trigger execution.

The automated checks and HTTP runtime checks are not human playtesting. Browser
automation was unavailable in this session, so visual interaction has not been
human-accepted. The UI source and its API interactions were reviewed, but that is
not equivalent to playing through the interface.

## PostgreSQL full-restart follow-up (mwb-8yp)

The first full AppHost stop confirmed that PostgreSQL's anonymous volume was
removed while the separate Dapr Redis containers remained available. Before the
stop, the two synthetic catalogue records were backed up with `pg_dump`. Their
records were restored into the new named volume once; no database or Dapr state
was cleared as recovery. A later restart showed that a named volume alone was
insufficient: PostgreSQL kept its initialized role password, while the AppHost's
generated password changed when the DLL was launched directly.

The repaired setup uses the Aspire volume `memory-workbench-postgres-data` at
PostgreSQL 18's `/var/lib/postgresql` mount. `scripts/run-local.sh` creates a
project-scoped `postgres-password` user secret only if it is missing, then
passes it to the AppHost as configuration. The AppHost reads that configured
secret for its PostgreSQL resource. Keeping this credential stable is required
because PostgreSQL applies `POSTGRES_PASSWORD` when the data directory is first
initialized; changing the container environment does not rotate an existing
database role. During recovery, the existing role was reconciled once to the
project secret using an isolated PostgreSQL helper on the same named volume.

Acceptance on 2026-11-13 used synthetic data only. After credential repair, the
AppHost was stopped with Ctrl+C and started again with `scripts/run-local.sh`;
the final restart did not run a restore or reset step. The API returned ready
and `/api/dashboard` returned both records. Before and after this final restart,
`cmp` confirmed exact equality for the provided fixture bytes, all 10 candidates,
the 8 accepted findings, and the reviewed ingestion status. The fixture bytes
hash to
`72e74b36f1d1aa46b4fd37a9e38bc572b76cbc58178467b5270e47b53a3669e7`; its
candidate decisions remain 8 Accepted and 2 Rejected. The malformed synthetic
upload also remained retrievable with bytes hashing to its content-addressed ID
`a4e54678ffcc21fb5b8e89f26ad975d3e07e9b282b211fdcf057f4ff49623e83`.
Catalogue and workflow states agreed after restart: the reviewed fixture was
`Reviewed` / `Completed`, and the malformed upload was `Failed` / `Failed`.
The dashboard reported two catalogue records, the fixture's findings endpoint
returned 8 items, and the candidate endpoint returned all 10 decisions.

`mise exec dotnet@10.0.401 -- dotnet test
tests/MemoryWorkbench.Core.Tests/MemoryWorkbench.Core.Tests.csproj --no-restore`
passed all 7 tests. The solution built with zero warnings and errors;
`dotnet format whitespace --verify-no-changes` and `bash -n scripts/run-local.sh`
also passed. These checks validate code and API behavior, not human visual
playtesting or recovery from host loss, explicit volume deletion, Redis loss, or
a crash between a review transaction and its separate Dapr notification.

Successor handoff: Beads issue `mwb-8yp` owns the implementation and runtime
evidence. The Beads actor is Andreas Dellrud; the current session used the Mail
identity FuchsiaThrush and Herdr pane `wV:p3`. The persistence reviewer in
`wV:p4` confirmed the PostgreSQL/Dapr state split and identified the separate
review-commit/notification crash window; it was not exercised by this restart
test. Keep PostgreSQL, Dapr Workflow, Redis, and Marten in future acceptance.
The local runtime remains available after the final successful restart.

## Limits and next boundary

- Extraction is deterministic and fixture-shaped, not model-based or semantic
  generalization. No provider, subscription or external data was used.
- Review is explicit, but this prototype has one local reviewer identity and no
  authentication or multi-user authorization model.
- The interruption evidence covers restarting the worker while a workflow waited
  for review. It does not establish recovery from PostgreSQL loss, Dapr runtime
  failure, host reboot, or arbitrary partially completed external effects.
- The sample's accepted test-result candidate is still a report from the source,
  not independent proof that the reported test passed or failed.
- No real conversation archive, private project data or credentials were
  ingested. No global configuration was changed and no publish, push or deployment
  was performed.

The first milestone stops at a runnable local application with evidence-backed
review and a proposed handoff. A fresh-session takeover and human visual
acceptance remain later experiments.
