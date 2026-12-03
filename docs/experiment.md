# First milestone experiment record

This record describes the historical Aspire/Dapr/Marten experiment. See the
[current runtime and local setup](../README.md#run-locally) after `mwb-ea7.6.4`.

## Scope and owner correction

Andreas clarified that Aspire, Dapr, and Marten are required experiment
objectives. A proposed single-app SQLite substitution was not approved. The
implementation and this validation retain the distributed stack. This correction
was made before milestone acceptance; no SQLite implementation was introduced.
Wolverine remains optional and is omitted because Dapr Workflow owns the ingestion
and review lifecycle.

The product is a local evidence workbench, not a general transcript-understanding
system. At the first milestone, the only accepted format was the synthetic
`memory-workbench-synthetic-session-v1` JSON fixture. That milestone archived
original bytes, extracted candidates, provided explicit review and returned
source-linked findings and a proposed handoff. Source text was never executed or
promoted to active agent instructions. The app does not write to Codex memory,
Beads, global skills, or unrelated project files. The current intake contract is
recorded under `Codex rollout adapter (mwb-ea7.4 implementation handoff)` below.

## Architecture and compatibility

- Aspire 13.6.5 hosts PostgreSQL, the API and processing worker.
- Dapr CLI 1.15.0 and runtime 1.15.3 host a durable Dapr Workflow.
- Marten 9.59.0 persists the source archive, ingestion state, candidates and
  review history in PostgreSQL.
- Dapr's local Redis component created by `dapr init` persists workflow state.
- The first milestone pinned .NET SDK 10.0.401. The [current requirements](../README.md#run-locally)
  document the SDK used by `scripts/run-local.sh` to build the solution and launch the AppHost.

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

## Autonomous continuity vertical slice (mwb-ea7.12)

Implementation and local acceptance on 2026-11-15 used synthetic records only.
No private rollout, companion-project data, provider credential or new provider
permission was read or configured.

The slice adds a separate autonomous-memory contract rather than relabeling the
manual review flag as truth. Agent submissions preserve a stable submission id,
exact project, submitting identity, evidence source and locator, uncertainty and
optional validity window. Current lifecycle, verification and authority are
independent fields. Ordinary observations can be retained as active without human
approval while remaining explicitly unverified and non-owner-authoritative.
Conversation is excluded from active retrieval. Exact duplicates, expiry,
corrections and caller-reported verification signals retain auditable history.
Reported support or refutation does not alter a claim until a trusted Verifier
examines the underlying evidence. Owner correction exists as a trusted persistence
contract, but no HTTP, MCP or UI caller can mint owner authority in this slice.

A versioned Dapr workflow invokes sequential bounded Curator and Verifier
activities. Each activity records its numerical item budget and terminal counts
in Marten and is idempotent under Dapr's at-least-once activity semantics. The
current role implementation is deterministic policy code exercised with synthetic
fixtures. It does not call a model and does not establish the later acceptance of
a provider-backed Curator or Verifier independently examining private evidence.
Exact-project Marten queries and the shared context composer provide the initial
targeted Librarian/indexing duty; no vector service or competing execution harness
was added.

Automated validation:

- Core tests passed 35/35 and cover lifecycle, authority, caller-reported verification isolation,
  duplicate distinctions, active expiry, correction protection, unsupported
  claims, conversation and rejected-correction currentness cases.
- PostgreSQL integration tests passed 5/5 against the local PostgreSQL
  resource with a generated disposable schema per test. They cover concurrent
  duplicate submission, overlapping maintenance, stale owner-correction rejection,
  process/store reopen, idempotent maintenance replay, fresh-session retrieval,
  retained uncertainty/authority and the earlier review recovery path. Aggregate
  runs skip these tests when no explicit test database is supplied.
- The solution build, formatter, HTML JavaScript parse and diff checks are part of
  final integration validation; exact final results are recorded in Beads.

Live local acceptance through the supported Aspire/Dapr stack:

- `postgres`, `worker` and `api` reached healthy state. One synthetic working
  session submitted an observation through HTTP without upload or per-record
  review. The Dapr workflow completed one Curator and one Verifier run with a
  budget of 100; each examined one item and reported `budgetExhausted: false`.
  Curator retained the observation. Verifier found no independent evidence and
  left it `Unverified` rather than promoting it.
- Same-id/same-payload retry returned the existing logical memory and completed
  workflow; same-id/different-payload returned an explicit conflict.
- A stateless MCP client listed exactly `get_project_context` and
  `submit_memory_observation`, then retrieved the exact scoped record with its
  evidence locator and uncertainty.
- A genuinely fresh Codex session was given only the MCP endpoint and exact
  synthetic project scope. It recovered the observation and provenance, treated
  `Active` as retained rather than verified, preserved the synthetic-evidence
  limitation, and correctly inferred no instruction, permission or owner approval.
  It did not inspect repository files, docs, Git, Beads or another session.
- An independent security review found that a caller-supplied owner identity on
  HTTP could manufacture owner authority. The route and UI write control were
  removed. The trusted persistence contract rejects a second correction made
  from an already-superseded stale view; a future Pilot Inbox integration must
  authenticate the durable owner decision before calling it.
- The `worker` resource was stopped while a second submission was made. The
  PostgreSQL record was observable as `Pending` while maintenance was unavailable.
  After only the worker resource restarted, the held Dapr invocation scheduled
  the workflow; Curator and Verifier both completed once and the record became
  active/unverified. This validates one real outage boundary, not arbitrary host,
  Redis or mid-external-effect failure.
- The final adversarial review was reproduced against the live stack. A caller's
  separate `Supports` report remained `AgentVerificationReport` and did not change
  the observation from `Unverified`. A running maintenance instance was forcibly
  terminated through Dapr, the supported retry endpoint purged and rescheduled the
  terminal instance, both idempotent activities completed, and the workflow reached
  `Completed`. Concurrent project maintenance also passed a PostgreSQL race test.
- No owner-correction write route is exposed by HTTP, MCP or the UI. The repository's
  trusted owner-correction contract remains covered by a database test that rejects
  a second correction from a stale, already-superseded target view.
- A second bounded read-only review of the corrected worktree found no remaining
  blocking or high-severity defect in the six reported findings. It explicitly did
  not accept the still-pending trusted Verifier or Pilot Inbox owner-correction scope.

These checks prove a coherent synthetic continuity path and bounded deterministic
maintenance policy. They do not prove model judgment quality, private-source
enrollment, query-level relevance, human visual acceptance, market demand or a
productivity improvement. The evaluation task `mwb-ea7.7` owns comparative quality
and intervention measurement after this implementation is integrated.

## Review persistence consistency follow-up (mwb-ea7.1)

Implementation handoff on 2026-11-13, based on commit `a1b371a`. New imports use
versioned `MemoryIngestionWorkflowV2` instances. Review requests prevalidate the
candidate and any already-persisted conflict, then raise a reviewer-bearing Dapr
external event. The workflow persists the candidate decision, one deterministic
review-history record, and ingestion status together in an idempotent Marten
activity. The API returns 202 with stable archive/candidate IDs only after the
worker confirms the event was accepted; the UI polls for a bounded interval and
leaves a pending/manual-refresh message if the decision is not yet visible.
Same-decision retries are idempotent, and a concurrent conflicting decision is
reported without failing the workflow.

Existing `MemoryIngestionWorkflow` histories remain registered unchanged so
Dapr can replay active V1 instances. Existing V1 ingestion records retain a
compatibility path that writes through Marten before raising the old signal; a
retry of the same decision re-raises the signal if the first notification was
interrupted. If an old V1 record has no Dapr state, scheduling selects V1 again
from its legacy workflow ID. New ingestion records use a versioned workflow ID
and avoid this legacy path. The current runtime acceptance must identify any
still-active V1 records and report them separately; the new automated test does
not exercise Dapr workflow history.

Automated checks on 2026-11-13:

- The repository-supported `mise exec dotnet@10.0.401` SDK path was used for
  final validation. An earlier temporary `/tmp` SDK workaround was unnecessary
  and was removed; no system packages, global configuration, or repository SDK
  pin were changed.
- `dotnet build MemoryWorkbench.slnx` passed with zero warnings and errors.
- `dotnet test MemoryWorkbench.slnx` passed all 7 core tests. The PostgreSQL
  test skipped without its explicit connection setting.
- The persistence integration test passed against a separate disposable,
  loopback-only PostgreSQL 18.3 container using synthetic data. It serializes
  the production `ReviewDecisionEvent` before a simulated process stop, reopens
  Marten with the candidate still pending and no history, delivers the durable
  event, then reopens again to verify original bytes, the candidate and workflow
  ID, persisted decision/history, reviewed catalogue state, duplicate replay,
  and explicit conflicting-decision behavior. Its cleanup drops only its
  generated test schema; the container is stopped and removed afterwards.
- `dotnet format MemoryWorkbench.slnx --verify-no-changes --no-restore` and
  `git diff --check` passed.

The automated persistence test exercises the durable event payload and Marten
restart boundary, but does not embed a Dapr sidecar or replay Dapr workflow
history. That integration boundary is covered by the local runtime acceptance
below. Existing V1 histories remain a migration limitation: a V1 process failure
after its Marten write but before notification still needs the same review request
to be retried. The retained runtime contains no active V1 workflow in that state;
its two V1 instances are already `Completed` and `Failed`, and all new imports use
V2.

### CTO runtime acceptance

GoldenOriole ran the recovery boundary against the retained local Aspire runtime
on 2026-11-13. Before the restart, the reviewed V1 source original hashed to
`72e74b36f1d1aa46b4fd37a9e38bc572b76cbc58178467b5270e47b53a3669e7`
and had 10 candidates (8 accepted and 2 rejected); the failed V1 source original
hashed to `a4e54678ffcc21fb5b8e89f26ad975d3e07e9b282b211fdcf057f4ff49623e83`.
After an exact-target AppHost stop and a normal project-owned restart, both
original hashes, both workflow identities and states, and the reviewed candidate
counts and decisions were unchanged.

A distinct synthetic source then created V2 archive
`4fa5a36150f03647bd82461458f3ee9df497f67c2964b1d03b8a428cc25a1ac8`.
Its workflow was suspended through Dapr after extraction. Reviewing candidate
`r1` returned HTTP 202 with stable IDs and `reviewPersisted: false`; Marten still
showed the candidate pending. The worker was restarted while the event remained
buffered, the workflow was resumed, and the accepted decision plus reviewer were
then persisted. Repeating the same review returned HTTP 200 without a second
history row; a conflicting rejection returned HTTP 409. The remaining candidates
were accepted through the same API. Final state was 10 accepted candidates, 10
new review-history rows, Marten ingestion `Reviewed`, and Dapr workflow
`Completed`.

This was an API/runtime acceptance, not a human visual browser pass. The in-app
browser surface was unavailable in this session, so UI claims remain limited to
source inspection and JavaScript syntax/behavior checks. Burst review events also
drained much more slowly than the six-second UI polling window; `mwb-ea7.10`
tracks a measured latency investigation while preserving the honest pending state.

## Codex rollout adapter (mwb-ea7.4 implementation handoff)

The bounded adapter accepts a Codex rollout only when a user explicitly selects
and uploads its `.jsonl` file. The server archives the uploaded bytes before
workflow parsing, keeps the original content-addressed SHA-256 and duplicate
behavior, and dispatches parsing from the archived filename. The API accepts at
most 16 MiB per upload. The app does not scan `~/.codex/sessions`, archived
rollouts, or any other local history. Owners must select only files they are
authorized to import.

The parser requires exactly one valid `session_meta` with a non-empty current
thread `id` (falling back to `session_id`) and `cwd`. `id` and `session_id` may
differ for forked threads. The value from `cwd` is source-reported working
directory evidence; it does not prove repository membership or authenticity.
Only non-empty `event_msg` `user_message` and `agent_message` string payloads
become request/assertion candidates. User message text follows the pinned Codex
normalization: when `## My request for Codex:` occurs, take text after its first
occurrence and trim it; otherwise trim the message. Agent message text is trimmed.
Blank JSONL lines are skipped without changing subsequent physical line numbers.
Record ids are `line-N`, with sequence N equal to the original 1-based physical
JSONL line for evidence lookup. Unknown valid records remain in the exact archived
original and are not interpreted.
Malformed JSON and invalid recognized payloads fail with line context. The
existing declared-synthetic JSON parser remains available by `.json` filename.
The `Synthetic` flag means the source format declares synthetic; Codex rollout
has no such field, so the adapter sets it false without claiming that the source
is real. Fabricated public-schema fixtures are test artifacts, not live-import
provenance.

The parser contract is grounded in the pinned public OpenAI Codex source at
commit `7194b2177643f3c639cfc5b29f6398c545b0e7e2`: [`recorder_tests.rs`
(`write_session_file`)](https://github.com/openai/codex/blob/7194b2177643f3c639cfc5b29f6398c545b0e7e2/codex-rs/rollout/src/recorder_tests.rs),
[`search.rs` conversation extraction](https://github.com/openai/codex/blob/7194b2177643f3c639cfc5b29f6398c545b0e7e2/codex-rs/rollout/src/search.rs),
and [`history/src/lib.rs` rollout line model](https://github.com/openai/codex/blob/7194b2177643f3c639cfc5b29f6398c545b0e7e2/codex-rs/history/src/lib.rs).
Implementation was developed against fabricated fixtures only; no live rollout
was ingested.

CTO integration acceptance rebuilt the API and worker in the retained local
Aspire runtime, then uploaded the fabricated public-schema fixture through the
HTTP API. The archive id matched the fixture SHA-256, downloading the preserved
original produced the same hash, and the two normalized candidates retained
physical evidence lines 4 and 8. Re-uploading the same bytes returned the same
archive with `duplicate: true` and did not add candidates. A malformed JSONL
variant remained downloadable with its original hash, recorded a line-specific
`Failed` ingestion, produced no handoff, and completed its workflow as a rejected
source. That last check found and fixed an activity retry defect: deterministic
format rejection now returns an explicit negative extraction result instead of
rethrowing indefinitely. No private history was enumerated or read. Acceptance
against a real rollout still requires Andreas to name the exact authorized file.

## Scoped retrieval and MCP facade (mwb-ea7.5)

The canonical retrieval contract is `GET /api/context?project=...`. The caller
must supply the exact source-reported project or working-directory value. The
response includes only accepted candidates from that exact scope and separates
current findings, superseded findings, source requests, open questions,
coordination evidence, and untrusted content. Pending, rejected, and cross-project
candidates are not returned. A reviewed correction supersedes an accepted claim
only when the stored source relationship names it; the older claim remains
inspectable in `supersededFindings`. If no accepted current knowledge finding
exists, the response abstains rather than manufacturing an answer.

The same contract is exposed at `/mcp` through the single read-only
`get_project_context` tool. The implementation pins the official
`ModelContextProtocol.AspNetCore` 2.4.0 package and uses stateless Streamable HTTP.
No MCP import, review, correction, execution, or permission-granting tool exists.
Local acceptance used an official 2.4.0 C# MCP client in a disposable project,
listed exactly that tool, and retrieved the same reviewed assertion and evidence
link as the HTTP API without changing global client configuration. HTTP acceptance
also verified an exact-scope finding, a structured missing-scope abstention, and a
400 response for blank scope.
