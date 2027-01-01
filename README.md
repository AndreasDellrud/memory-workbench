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
is an explicit conflict. The API commits each observation and its maintenance
job together in Marten/PostgreSQL. Its background worker runs the bounded
Curator and then Verifier, reusing committed phase results after a restart.
The core role logic is deterministic and fixture-testable. It reconciles exact
duplicates, corrections, conversation and explicit expiry. An optional CLI
advisor can suggest semantic relationships within an exact scope. Caller-reported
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
filters and inline record history. The owner-approved [local factual correction API](docs/owner-correction.md)
requires a separate owner credential and an exact target revision. The UI and companion
routes cannot issue corrections. Durable Pilot Inbox delivery remains deferred.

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
text. Re-importing the same content returns `410 Gone`. A source becomes
eligible for deletion when it reaches `Reviewed` or `Failed`. The deletion
transaction removes the catalogue records and makes accepted review requests
obsolete, so a replay cannot recreate the source.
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

During ordinary curation the semantic advisor can propose tags for untagged
Pending observations, including the first observation in a scope. Its prompt
includes up to 128 existing scope tags for reuse, ranked by record frequency. The
planner applies up to five distinct
valid slugs and records the advisor, added tags and rationale in the observation
history. Existing tags and owner corrections are preserved. When the advisor is
disabled or fails, deterministic curation proceeds without its suggestions.

Tag frequency counts cover unexpired Active, Disputed and Pending observations
and corrections in the exact scope, counting each tag once per record. During
backfill, valid proposals from earlier batches carry over into later batches'
vocabulary counts. The advisor aims for two or three relevant tags per
observation; five is the maximum, not a quota. Optional tag suggestions for
operators are deferred.

To tag current, unexpired Active or Disputed observations, select an exact scope in the
local UI and choose **Backfill tags**. The limit is 1–1,000 observations
(default 100). Backfill sends batches of up to 12 observations within a shared
60-second advisor budget. Completed batches can still be applied when that budget
expires. Only an explicit backfill examines these observations for tagging.
The equivalent operator request is `POST /api/memory/tag-backfill` with JSON
`{ "scope": "personal", "maxItems": 100 }`. Like other scope-management
actions, it requires loopback access and the antiforgery cookie and request token.
A `202 Accepted` response contains the queued `runId`. Find its result in
`GET /api/memory-maintenance/runs?scope=personal` or in the selected scope panel.
The run’s `backfill` summary reports attempted batches, failures, invalid and
empty responses, and proposals received and usable. Compare these with
`changedItems` and the reason given for skipped work. See the
[Windows fixture check](docs/tag-backfill-validation.md) for a synthetic test.

Select **Verify scope** in scope maintenance to queue a repository check for up to
1–1,000 active or disputed project memories. The loopback operator endpoint
`POST /api/memory/verify` accepts `{ "scope": "Example", "maxItems": 100 }`
with the same antiforgery cookie and request token as tag backfill. The response
is HTTP 202 with a `runId`. Inspect the completed run at
`GET /api/memory-maintenance/runs?scope=Example` and the affected records’ history.
Ordinary submissions do not queue repository checks.

Map each exact, case-sensitive project scope to an absolute local checkout in
the service configuration, for example:

```json
{
  "Verifier": {
    "ScopeRepositories": { "Example": "/srv/checkouts/example" },
    "Enabled": false,
    "Provider": "codex",
    "AllowedProviders": "agy,codex"
  }
}
```

The equivalent environment setting for the example mapping is
`Verifier__ScopeRepositories__Example=/srv/checkouts/example`. Tier 1 reads
committed Git objects at the HEAD captured for the run. Use a standard checkout
with its own unlinked `.git` directory and local object store. Cite a file using
evidence type `git`, `repository`, or `file`, a repository-relative locator such as
`src/Parser.cs#L12-L20`, and the cited commit SHA as the source ID when known.
An absent path at HEAD can mark a record Stale. An unreachable commit leaves
the claim unresolved. Source IDs that are not hexadecimal commit IDs are treated
as file-only citations. An unmapped project completes with no examinations.
The operator action accepts project scopes only and skips owner corrections.

Tier 2 is opt-in. Set `Verifier:Enabled` to true to send bounded excerpts and
claim text to the configured CLI provider. Supported providers are `agy`, `codex`,
`copilot`, and `claude`. Include the selected provider in `Verifier:AllowedProviders`.
The process uses a temporary working directory. Supply the provider's service
credentials through its environment. Optional settings include `Verifier:Model`,
`Verifier:Executable` (absolute path), and `Verifier:TimeoutSeconds` (1–60).
A verdict needs exact lines from the captured snapshot. If the advisor is
unavailable, returns invalid evidence, or exhausts the shared 60-second budget,
an unverified claim stays Unverified. The dashboard shows the configured scope
count and Tier 2 status. Inspectors and filters show Unverified even though list
cards omit the default badge.

To consolidate or rename tags, select an exact scope and use **Merge or rename
tag**. `POST /api/memory/tags/merge` accepts JSON such as
`{ "scope": "personal", "sourceTag": "old-tag", "targetTag": "new-tag", "reason": "Consolidate names" }`;
`reason` is optional. The response's `updatedCount` reports how many records
changed. Each changed record gets a history entry. The merge applies to Active or Disputed records in
the exact scope and skips OwnerCorrections. It requires loopback access and the
antiforgery cookie and request token, like backfill.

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

For a Docker-only setup with the UI and MCP endpoint, see the
[Docker quickstart](docs/docker-quickstart.md).
For the portable skill and setup, see [agent instructions](docs/agent-instructions.md).

Requirements: Docker, OpenSSL, and a .NET 11 SDK satisfying `global.json`
(11.0.100 with same-feature-band patch roll-forward). The repository script uses
the mise-managed SDK when `mise` is installed.

```bash
./scripts/run-local.sh
```

The AppHost enables HTTP and background maintenance metrics to the shared local OTLP/HTTP receiver
at `http://127.0.0.1:4318/v1/metrics`. Set `Metrics__Enabled=false` to disable
export or `Metrics__Endpoint` to override the complete metrics URL. See
[API and maintenance metrics](docs/metrics.md) for instruments, privacy boundaries and
validation evidence.

Open the Aspire dashboard URL printed by the AppHost. The API and review UI are
available at the `api` resource endpoint. Import `fixtures/session-example.json`
or an explicitly selected Codex rollout export through the UI. Aspire starts
PostgreSQL and one Memory Workbench API process. The API stores original source
bytes, ingestion progress, review receipts, and background jobs in PostgreSQL.
A source waiting for a review stays in `AwaitingReview` until a decision is
submitted. It holds no worker slot or database lock. `GET /health` returns 503
until the background worker reaches the queue and when its queue checks fail.

The MCP endpoint uses the official C# SDK in stateless Streamable HTTP mode. It
exposes exact-scope retrieval and one narrow observation-submission tool. MCP has
no import, owner-correction, execution or permission-granting tool.

PostgreSQL data uses the named `memory-workbench-postgres-data` volume and the
AppHost's project-scoped user secret. Stopping the AppHost preserves the
catalogue and pending jobs. Stop it with Ctrl+C. For an isolated local run,
supply a temporary `Disposable__PostgresPassword` and use
`./scripts/run-local.sh --disposable`.

For database snapshots that include pending jobs, see
[backup and inspection restore](docs/backup-restore.md). For restart behavior,
migration from the previous runtime, and bounded operational reconciliation,
see [accepted-work recovery](docs/accepted-work-recovery.md).

The live installer runs one `memory-workbench-api.service` and the existing
dedicated PostgreSQL container on port 5518. On upgrade it stops and disables
the legacy `memory-workbench-worker.service` and preserves its files and data.
Installation and live service changes require operator action.

### Semantic curator by machine

The live installer enables the semantic curator with `agy` and the allowlist
`agy,codex` by default. Keep that allowlist on a personal workstation and set
`MEMORY_WORKBENCH_CURATOR_PROVIDER=codex` if you use Codex there.

On a work laptop approved to send memory excerpts to GitHub Copilot, select it
explicitly and allow only that provider.

```bash
MEMORY_WORKBENCH_CURATOR_PROVIDER=copilot \
MEMORY_WORKBENCH_CURATOR_ALLOWED_PROVIDERS=copilot \
./scripts/install-live-workstation.sh
```

Set `MEMORY_WORKBENCH_CURATOR_ENABLED=false` for deterministic curation only.
`MEMORY_WORKBENCH_CURATOR_EXECUTABLE` overrides the executable path (default
`/usr/bin/<provider>`). `MEMORY_WORKBENCH_CURATOR_MODEL` selects a CLI model.
For other launches, the corresponding environment keys are
`SemanticCurator__Enabled`, `SemanticCurator__Provider`,
`SemanticCurator__AllowedProviders`, `SemanticCurator__Executable` and
`SemanticCurator__Model`. The app defaults to disabled, with `agy,codex` as its
allowlist. An empty allowlist blocks every provider. An unknown or disallowed
provider leaves deterministic curation in use.

Copilot runs non-interactively with model tools disabled and temporary CLI state.
Supply its authorized `COPILOT_GITHUB_TOKEN` through the service environment
using your approved credential setup. The selected CLI receives a bounded prompt
with excerpts from the current memory scope.

For optional Claude Code on Linux, see [Claude Code setup and limitations](docs/claude-advisor.md).
Both roles require explicit allowlisting. Opening the picker never contacts Claude.

## Choose maintenance providers

Open **Providers** on the operator dashboard. Save **Semantic assessment**,
**Tag generation and backfill**, and **Tier 2 Verifier** independently.
The original saved curator preference remains the starting point for both
curator tasks until each has its own save. Both use the same `SemanticCurator`
service policy. Verification retains its own `Verifier` policy and saved choice.
Explicit model choices take precedence over workload defaults.

Mixed jobs request relations and tags separately under one advice deadline.
Only the assessment advisor receives existing comparison records. The tagging
advisor receives untagged candidates and the bounded scope vocabulary. If one
route fails, valid advice from the other still goes through deterministic policy.
Tag backfill uses only the tag route.

Choose **Provider default** to clear a previous model override. For subscription-backed
Codex, new tag generation and backfill selections use `gpt-6-luna` based on the
[offline benchmark](experiments/curator-models/README.md). Semantic assessment,
verification and inherited curator preferences retain `gpt-6.2-sol` when unpinned.
Other providers and Codex without a subscription mount receive no model argument.

The dashboard lists every supported provider for each role. Only allowed
providers are checked. Copilot discovery uses the service's CLI executable and
token environment in a disposable home. It does not use a developer's saved
interactive login. Opening **Providers** also requests discovery for disabled
roles. Refresh to check for changes. Saves and new jobs recheck the selected
providers. If the CLI reports that the service is signed out, Workbench blocks that provider.
If the CLI cannot negotiate SDK protocol 4 or model listing fails, only
**Provider default** is offered for Copilot. An unavailable explicit primary
stops that advisor. An unavailable fallback leaves the primary in use.

Workbench uses the [Copilot SDK model listing](https://docs.github.com/en/copilot/how-tos/copilot-sdk/troubleshooting/compatibility)
and passes an explicit [CLI model](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-command-reference)
only when selected. The SDK runs against the installed executable over stdio.
No bundled CLI is downloaded. Discovery filters custom models, disabled policy
entries and unrecognized identifiers. To expose additional **public** IDs, set
`SemanticCurator__CopilotPublicModels` or `Verifier__CopilotPublicModels` to a
comma-separated list. Only IDs also returned by that role's runtime qualify.
Use public IDs only.

Codex discovery uses the isolated app server, checks the active ChatGPT
account without requesting a refresh and pages through visible models.
Antigravity runs `agy models` with the same isolated service credentials as
its advisor. Neither probe changes accounts or reads a developer home.
Discovery accepts recognized public model IDs only. Native probes have a
five-second deadline, a 2,097,152-character output budget and a
512-model limit. Codex requests up to 16 pages of 20 entries each.
An unsupported probe offers only **Provider default** for new selections.
Unlisted saved models stay stored and hidden, and require renewed discovery
or an explicit replacement. Private native models supplied through service
configuration remain **Local model**. A catalog entry does not guarantee
a successful inference request.

Each save replaces just that role's preference in the local Workbench PostgreSQL
database. The worker reads it at the start of the next maintenance run, with no
restart. A running job keeps its choices across batches. Service configuration
supplies the initial selections and still controls enablement, allowed providers,
timeouts, credentials and exact repository mappings. The role's `Executable`
override applies only to its original configured provider. For other selections
or when that override is absent, use absolute per-provider paths such as
`Verifier__Executables__copilot` or `SemanticCurator__Executables__codex`.
Defaults are `/usr/bin/<provider>` on Linux and native `.exe` files on the
Windows service PATH. Windows also needs `git.exe` on that PATH for repository
verification. Use trusted absolute directories. Shell shims are unsupported.
Antigravity runs in a disposable home for all tasks. Supply approved service
credentials through AGY_ADC_AUTH, GOOGLE_APPLICATION_CREDENTIALS, GOOGLE_API_KEY
or GEMINI_API_KEY. Interactive home-directory credentials are unavailable.
Saving a disabled role prepares its next selection without enabling it.

Quota fallback is **Off** by default. Choose a different allowed provider only
if it may receive the same bounded input. An explicit quota diagnostic on a
failed CLI exit retries that batch once with the alternate and uses it for the
remaining batches within the same deadline. Generic HTTP 429 responses, mixed
diagnostics, authentication errors, timeouts and invalid advice do not qualify.
The next run starts with the primary. Removing an allowed fallback leaves a
valid primary in place. A revoked primary makes that advisor inactive until an
allowed selection is available. The dashboard shows the next selection and the
last CLI started by this API process, including whether it was a fallback.
Attempt status resets on restart and does not imply a successful result.

### Set Codex defaults from the operator host

After deploying the API and its static assets, check `GET /api/dashboard`.
Both roles default to `agy,codex`. Keep that allowlist on the personal workstation.
Other deployments that authorize Copilot must explicitly allow it for each role.
Confirm Codex works in each role's service environment before changing the defaults.
For subscription access, configure the API service with both
`SemanticCurator__CodexAuthFile` and `Verifier__CodexAuthFile` pointing to the
absolute path of the existing ChatGPT subscription's `auth.json`. Use a private,
non-symlink file (mode 0600 or 0400) readable by the service user. Keep credentials
out of the repository and operator requests. Restart the service to apply these
environment settings. Preserve role enablement and the verifier's scope mappings.

This requires Linux, the system `/usr/bin/codex`, `/usr/bin/bwrap`, permission to
create a bubblewrap sandbox, and outbound subscription access. Each invocation
mounts the login read-only with disposable homes. Advisor execution uses a
text-only model catalog. Discovery reads the native catalog without starting a turn.
Advisors do not inherit API keys, refresh the login or use the interactive home.
An expired login requires renewal outside Workbench. A failed login cannot trigger
quota fallback. The dashboard's executable check does not verify authentication.
Check the effective model under the last attempt and confirm usable output.

The dashboard returns `semanticCurator`, `tagGeneration` and `verifier`.
Their operator PUT routes end in `curator`, `tags` and `verifier`, respectively.
Send `X-Provider-Picker: open` on dashboard GETs to discover disabled roles.
All three expose `providers`, `allowedProviders`, `models`, `stale`,
`enabled`, `active`, `executableAvailable` and `lastAttempt`. Confirm that
all allow Codex before setting them. Use the local operator listener. Restricted
companion credentials cannot perform these requests. The following Bash example
uses the workstation port and keeps the antiforgery cookie in a temporary file.

```bash
(
  set -euo pipefail
  base=http://127.0.0.1:5117
  cookie=$(mktemp)
  trap 'rm -f -- "$cookie"' EXIT
  curl -fsS "$base/api/dashboard" | jq -e \
    '[.semanticCurator, .tagGeneration, .verifier] | all(.allowedProviders | index("codex") != null)'
  token=$(curl -fsS -c "$cookie" "$base/api/antiforgery" | jq -er .token)
  for role in curator tags verifier; do
    curl -fsS -b "$cookie" -X PUT "$base/api/operator/providers/$role" \
      -H "RequestVerificationToken: $token" -H 'Content-Type: application/json' \
      --data '{"provider":"codex","model":null,"fallbackProvider":null,"fallbackModel":null}'
  done
  curl -fsS "$base/api/dashboard" | jq '{semanticCurator, tagGeneration, verifier}'
)
```

Each PUT returns HTTP 200 on success. The three saves are independent. Omitted
optional fields are equivalent to null. Use only a model ID listed for that
provider, including for `fallbackModel`. The API rejects extra fields, unknown
models and disallowed providers. It cannot change grants or CLI arguments.

Run `node scripts/test-discussions-browser.mjs --providers` for the isolated
Chromium and PostgreSQL regression scenario.

## Validate

```bash
mise exec dotnet@11.0.100 -- dotnet test MemoryWorkbench.slnx
```

Changes to the Claude advisor require a Linux validation run with working
Bubblewrap, GNU timeout, Python 3 and a disposable PostgreSQL database.
After restoring the solution, set `MEMORY_WORKBENCH_TEST_DATABASE` and run
`scripts/test-claude-sandbox.sh`. This lane rejects skipped tests and runs
synthetic executables inside the real sandbox without a Claude account.

The PostgreSQL recovery tests run when `MEMORY_WORKBENCH_TEST_DATABASE` names a
disposable or authorized test database. They otherwise skip rather than silently
using product data.

See [docs/experiment.md](docs/experiment.md) for the stack compatibility record,
acceptance evidence, and limitations.

For ordinary Codex, see [scoped read-only MCP setup](docs/codex-companion.md). Existing restricted grants require explicit per-grant opt-in; configuration examples do not modify global Codex settings.

For a separate persistent synthetic workstation endpoint, see the [workstation service profile](docs/workstation-profile.md). Installation and lifecycle require explicit operator action.
