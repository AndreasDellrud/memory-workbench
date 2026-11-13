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
The local PostgreSQL container has no project data volume and is disposable;
restarting the full AppHost may discard its records. Dapr's initialized Redis
container persists workflow state across AppHost starts on this machine, so a
fresh local experiment run may need its own clean Dapr state. The validation
cleared only the task-created `dapr_redis` container before running the fixture.
These local defaults are for experimentation, not production.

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
