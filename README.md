# Memory Workbench

Memory Workbench is being developed as a local-first, evidence-governed memory
product for developers who resume agent-assisted work across sessions and tools.
The accepted first product hypothesis, release gates and evidence limits are in
[the product decision](docs/product-market-decision.md); the owner-approved scope
and execution authority are in [the CTO mandate](CTO-MANDATE.md).

The target workflow is autonomous capture, bounded internal maintenance and
agent retrieval, with owner inspection and correction rather than routine manual
curation. See [the accepted maintenance plan](docs/product-market-decision.md#owner-decision-autonomous-memory-and-bounded-maintenance).
The interfaces below describe the current implementation, not that completed target.

Memory Workbench is also the intended knowledge partner for AgentOS's near-term
collaborative continuity. The [accepted integration objective](docs/product-market-decision.md#agentos-collaborative-continuity)
focuses on carrying purpose, reasoning and evidence into a fresh session without
owner curation. Both products retain useful independent operation; integrated
acceptance remains to be demonstrated.

## Current runnable slice

The implementation is an experimental vertical slice for agent-submitted,
evidence-linked observations and scoped successor retrieval. Submissions use a
stable caller id, exact project scope, actor, evidence locator and uncertainty.
The same id and payload is idempotent; changing the payload under an existing id
is an explicit conflict. A durable Dapr workflow runs bounded Curator and
Verifier roles over the single Marten/PostgreSQL store. The current role logic is
deterministic and fixture-testable: it reconciles exact duplicates, corrections,
conversation and explicit expiry without making provider calls. Caller-reported
verification signals are retained but cannot promote or refute a claim. This is
the policy and recovery foundation for later model-backed agent runs, not evidence
that semantic extraction or independent live-source verification is complete.

Ordinary observations can become active without per-record owner approval, but
they remain `AgentObservation` and `Unverified` until a trusted verifier actually
examines the underlying evidence. Conversation is excluded from knowledge;
expired records remain inspectable as stale and are filtered at retrieval time
even before a maintenance sweep records that transition.
Maintenance cannot supersede an owner correction or grant instruction, permission
or owner-decision authority. The local UI opens with an all-scope overview and supports search, exact-scope
filters and inline record history. It intentionally has no owner-correction write until a narrow,
authenticated Pilot Inbox decision integration exists; accepting a caller-supplied
owner name would not establish owner authority.

The earlier source-review path remains available for archiving a selected source,
reviewing evidence-linked knowledge candidates, and composing a scoped successor
handoff. It accepts declared-synthetic
`memory-workbench-synthetic-session-v1` JSON fixtures and explicitly uploaded
OpenAI Codex rollout JSONL exports. Choose only files you are authorized to
import. The app reads no other files and never scans local session histories.
Each upload is limited to 16 MiB. Codex `cwd` is retained as a source-reported
working directory; it does not verify project membership or source authenticity.
The adapter does not infer general meaning from arbitrary transcript records.
Before deleting a reviewed or failed source, download
`GET /api/sources/{archiveId}/export`. The ZIP contains the byte-identical
original as `original.bin` plus a manifest with source metadata, ingestion state,
candidates and review history. Delete through `DELETE /api/sources/{archiveId}`
with JSON `{ "confirmSha256": "<archive id>" }`. Deletion removes the original
and its catalogue records but retains a content-addressed tombstone without source
text; re-importing the same content returns `410 Gone` instead of allowing retained
workflow state to recreate it. Deletion is refused until both the catalogue and
the Dapr workflow are terminal, then purges the retained workflow history. If
that purge is temporarily unavailable, the API reports that catalogue deletion
succeeded and asks the caller to repeat the same idempotent request. Active
imports cannot be deleted.
These are local operational endpoints and do not yet establish an authenticated
owner boundary. The exact-hash confirmation prevents accidental source mismatch;
it is not authorization. Keep the development API on loopback and do not expose
the deletion endpoint to an untrusted network.
Reviewed imports and active agent memory can be retrieved for one exact project scope
or explicit owner/personal cross-project scope (`owner:<exact-owner-id>` or `personal`)
through `GET /api/context?project=...` (or `?scope=...`) or the Streamable HTTP MCP
endpoint at `/mcp` using the `get_project_context` tool. Retrieval never performs fuzzy
matching or implicit cross-scope bleed and returns an explicit abstention when no
accepted current finding or retained current observation exists. Source requests and
coordination records remain separate evidence and grant no execution or permission
authority; owner/personal scope observations remain `AgentObservation` / `Unverified`
and never establish inferred preferences, instructions, or permissions.
In standalone mode, `GET /api/memory/scopes` summarizes the stored lifecycle
states by exact scope. `GET /api/memory/search` returns a page with
`items`, `totalCount`, `limit` and `offset`. It accepts an optional exact
`project` or `scope`, `scopeKind`, `lifecycle`, `kind`, `verification` and
`q` for case-insensitive substring search. Use `kind=Conversation` to find
conversation records. Pages default to 25 records, with a limit of 100 and an
offset of at most 100,000. Sort defaults to `newest` and also accepts `oldest`.
The original `GET /api/memory?project=...` exact-scope array remains available.
Restricted companion grants cannot call the inspection endpoints.

The local UI can move an active, unexpired observation to another exact scope or
retire an observation with an audit reason. `POST /api/memory/{memoryId}/move`
accepts `sourceScope`, `targetScope` and `reason`. `POST /api/memory/{memoryId}/retire`
accepts `sourceScope` and `reason`. When supplied, `sourceScopeKind` and (for moves)
`targetScopeKind` must be `Project` or `Owner` and match the corresponding scope.
Both endpoints require a loopback connection and host and the cookie and
`RequestVerificationToken` from `GET /api/antiforgery`. Repeat the same request
to retrieve its original audit entry. The history endpoint shows both sides of a
move through `linkedMemoryId` and `linkedScope`, and shows the reason for retirement.

Agents submit an observation through `POST /api/memory/submissions` or the
idempotent MCP `submit_memory_observation` tool. The broader HTTP contract also
supports reported outcomes, evidence-linked corrections, verification evidence,
conversation classification, maintenance retry, history and run inspection.

For a restricted local companion integration, see the
[companion API contract](docs/companion-api.md). It documents REST grant scope, opted-in read-only MCP, and deployment
limitations. Documented disposable joint consumer trials established bounded
acceptance; protected deployment remains unproven.

## Run locally

Requirements: Docker, OpenSSL, and a .NET 11 SDK satisfying `global.json`
(11.0.100 with same-feature-band patch roll-forward). The repository script uses
the mise-managed SDK when `mise` is installed and starts the pinned local
Dapr CLI/runtime when needed:

```bash
./scripts/run-local.sh
```

The AppHost enables API and worker metrics to the shared local OTLP/HTTP receiver
at `http://127.0.0.1:4318/v1/metrics`. Set `Metrics__Enabled=false` to disable
export or `Metrics__Endpoint` to override the complete metrics URL. See
[API and worker metrics](docs/metrics.md) for instruments, privacy boundaries and
validation evidence.

Open the Aspire dashboard URL printed by the AppHost. The API and review UI are
available at the `api` resource endpoint. Import `fixtures/session-example.json`
or an explicitly selected Codex rollout export through the UI. Aspire runs
PostgreSQL, the API, and worker; Dapr Workflow owns the durable ingestion/review
wait; Marten stores immutable source bytes, source status, candidates, and review
history. Dapr's local Redis from `dapr init` stores workflow state. Wolverine is
optional and is not included in this slice.

The MCP endpoint uses the official C# SDK in stateless Streamable HTTP mode. It
exposes exact-scope retrieval and one narrow observation-submission tool. MCP has
no import, owner-correction, execution or permission-granting tool.

`./scripts/setup-local.sh` prepares local tool downloads. PostgreSQL catalogue
data uses the named `memory-workbench-postgres-data` volume and the AppHost's
project-scoped user secret, so ordinary AppHost stops preserve the catalogue.
Do not remove that volume to recover a workflow. Dapr system containers started
during validation are left running. Stop the AppHost with Ctrl+C when done.
For the committed-data-only database artifact and isolated inspection restore,
see [the local backup and restore guide](docs/backup-restore.md); it does not
recover Dapr workflow state or resume application work. Its `toolRevision` gate
identifies the backup-tool checkout and does not establish running application
or database schema compatibility.
For bounded reconciliation and redispatch of durably captured review and
maintenance requests, see [accepted-work recovery](docs/accepted-work-recovery.md).
Its result distinguishes queued dispatch from applied database effects and leaves
legacy coverage unestablished.

## Validate

```bash
mise exec dotnet@11.0.100 -- dotnet test MemoryWorkbench.slnx
```

The PostgreSQL recovery tests run when `MEMORY_WORKBENCH_TEST_DATABASE` names a
disposable or authorized test database. They otherwise skip rather than silently
using product data.

See [docs/experiment.md](docs/experiment.md) for the stack compatibility record,
acceptance evidence, and limitations.

For ordinary Codex, see [scoped read-only MCP setup](docs/codex-companion.md). Existing restricted grants require explicit per-grant opt-in; configuration examples do not modify global Codex settings.

For a separate persistent synthetic workstation endpoint, see the [workstation service profile](docs/workstation-profile.md). Installation and lifecycle require explicit operator action.
