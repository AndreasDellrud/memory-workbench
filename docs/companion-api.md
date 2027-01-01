# Restricted companion API

This document describes the local HTTP contract for a companion agent. It is
fixture-tested, and the bounded disposable AgentOS trial below established live
producer–consumer acceptance. The AgentOS lead owns consumer integration.

## Disposable joint acceptance — 2026-11-18

Memory Workbench `80674b55f26f8ca1e50f8814e2598052a754f80b` served a
restricted loopback API against a fresh PostgreSQL 18.3 database and isolated
Dapr 1.15.3 state. The AgentOS exercise was an uncommitted executable built
against checkout `bfc2cb71967d84b2e4a98c6efc4221cb07e01e3a`, identified by
SHA-256 `9e11132520f6ad739fa95f7d74b96618821f88f454536ba2b04f40df40df3cca`.
A private launcher pinned the reviewed input and executable dependencies and
injected an ephemeral trial credential. No private enrollment or product service
change was involved.

One AgentOS process submitted the reviewed controlled-service finding, and a
different process with a fresh empty state directory retrieved the same memory
through the restricted context endpoint. AgentOS independently compared the
returned text, evidence locator, uncertainty, caller, project and source against
the agreed input. The record remained `Active`, `AgentObservation` and
`Unverified`; storage and retrieval did not promote its authority or certainty.
The reader did not receive the publication file or publisher outbox.

Before publication, producer checks established an empty context, denial of
unauthenticated context access, and denial of authenticated alternate routes.
This trial proves scoped HTTP publication, maintenance and fresh-process recall
for one reviewed observation. It does not establish model-level use of recalled
knowledge, private-source enrollment, protected deployment or general process
confinement. Durable evidence and ownership are recorded in `mwb-ea7.12.5` and
AgentOS `agentos-7up.4.2` (Agent Mail readiness 802 and consumer acceptance 804).
After acceptance, the trial processes, containers, anonymous volumes, launcher,
credentials and publisher/reader state were removed. Only sanitized receipts
were retained. The trial URL is retired; this result does not provide a standing
listener or reusable credential.

## Controlled-host trial — 2026-11-18

A second disposable trial used Memory Workbench `1c7706c` with a pinned AgentOS
`930bd00` host. The producer published the same reviewed observation once into
the exact task-project scope and verified its text, uncertainty and provenance
through restricted context retrieval. It remained `Active`, `AgentObservation`
and `Unverified`. A private launcher verified the approved host binaries and
injected the exact scope, record selector and ephemeral credential. AgentOS alone
owned invocation and stop handling for the host, controlled service and model.

After the setup baseline was frozen, producer request metadata recorded exactly
one additional `GET /api/context`, returning HTTP 200 at
`2026-11-18T12:59:54.640Z`. The producer operator made no requests during that
window. AgentOS recorded one authenticated turn reaching `Diagnosed`, with two
current authorized reads and citations to that attempt's journal/status evidence.

This combines observed live transport with the consumer's recorded outcome.
Exact live prompt bytes were not captured, so context delivery is inferred from
the pinned host path and successful request rather than directly observed at the
model boundary. It does not prove independent historical recall or that the model
relied on the earlier finding. Producer evidence and cleanup belong to
`mwb-ea7.12.6`; consumer acceptance and its best-effort runtime cleanup limits
belong to AgentOS `agentos-7up.4.5` (Agent Mail 819, 822 and 823).
After AgentOS confirmed host stop, the producer processes, containers, volumes,
ephemeral credential, publisher state and launcher were removed and independently
checked absent. The trial URL is retired; sanitized receipts retain the request
baseline and final delta.

## Conversation trial — partial outcome, 2026-11-18

The next disposable trial used Memory Workbench `eb50920` and a pinned
conversation consumer. Its publisher snapshot was frozen before concurrent
consumer builds, and the private launcher remained disabled until the final
consumer binary hashes were agreed. One reviewed observation was seeded with
its original uncertainty and `AgentObservation` / `Unverified` status.

Producer metadata recorded two post-readiness context GETs, both HTTP 200, with
no operator requests during the conversation window. AgentOS reported that the
first fresh turn answered and the foreground correction was acknowledged. The
second fresh turn was submitted but rejected a late `account/updated` event,
released no answer, and the CLI exited 1. Both authorized turns were consumed;
no retry was performed.

The two successful retrievals do not establish two successful answers or prove
that the second turn interpreted the correction. The consumer outcome remains
partial. Producer evidence belongs to `mwb-ea7.12.7`; consumer results and
follow-up belong to AgentOS `agentos-7up.4.8` (Agent Mail 838, 841 and 842).
The read-only database check found one original memory, unchanged text and
uncertainty, and only its submission, Curator and Verifier history events. No
correction was persisted to Memory Workbench (Agent Mail 843 and 844).
After the consumer stopped, all producer processes, containers, anonymous volumes,
credentials, publisher state and the launcher were removed and independently
checked absent. Only sanitized evidence and artifact manifests were retained;
the listener and credential reference are retired.

## Conversation rerun — 2026-11-18

Andreas separately approved one fresh two-turn rerun after the AgentOS startup
fix. Memory Workbench `eb50920` supplied a new isolated producer and the same
reviewed observation under a fresh project scope. The updated publisher and four
consumer assemblies were hash-pinned, and the no-argument launcher checked those
consumer hashes before execution. AgentOS owned both turns and the foreground
correction; Memory Workbench did not invoke the consumer or model.

AgentOS reported both live turns passed and the consumer exited 0 with no retry.
The first answer cited the exact memory and prior exclusion. The second applied
the scoped, owner-reported attribution to the later run while preserving the
original exclusion and uncertainty. This consumer assessment belongs to AgentOS
`agentos-7up.4.8` (Agent Mail 861); producer acceptance belongs to
`mwb-ea7.12.8`. The earlier partial trial remains a separate result.
AgentOS recorded the consumer evidence in `e386b57`,
`docs/validation.md#live-foreground-conversation-rerun`, against code `e0f1844`.
Owner-rated interaction quality remains open.

Producer metadata independently recorded two post-baseline context GETs, both
HTTP 200, at 14:16:37.859Z and 14:17:09.468Z, with no operator requests in that
window. These transport receipts do not capture exact prompt bytes or independently
prove model reliance; the completed answers are separately documented consumer
evidence.

The read-only database check found only the original memory and submission, with
unchanged text, uncertainty, provenance and `AgentObservation` / `Unverified`
status. Its history contained only submission, Curator and Verifier events; no
correction was persisted. After the explicit consumer stop, all owned processes,
containers, anonymous volumes, credentials, raw logs, executable snapshots,
publisher state and launcher were removed. Root independently verified the nine
sanitized receipt hashes and absence of owned processes, containers, volumes and
listeners (Agent Mail 865, 866 and 868). The operator's before/after comparison
found the 18 pre-existing containers unchanged. The trial URL and launcher are
retired; AgentOS's project, conversation state and credentials were left untouched.

## Enrollment and startup

Restricted mode is enabled by a present `CompanionAccess` configuration section
with `Mode` exactly `Restricted` and at least one distinct grant. If the section
is absent, the API is unprotected for standalone development. A present but
invalid section fails startup; it never falls back to unprotected mode.

Each grant binds one exact `Caller`, `Project` (an exact project scope or explicit
owner/personal scope `owner:<exact-owner-id>` / `personal`), optional `OwnerScopes`
(an array of additional distinct exact owner/personal scopes), and a non-empty list
of exact `SourceIds` to a configured SHA-256 digest. The digest is SHA-256 over the
UTF-8 bytes of the 64-character hexadecimal bearer token. Configure only the
digest; do not put the bearer token in application configuration. This is a
shape-only example with a non-enrolled placeholder digest, not a usable
credential:

```json
{
  "CompanionAccess": {
    "Mode": "Restricted",
    "Grants": {
      "example-only": {
        "Caller": "EXAMPLE_CALLER",
        "Project": "EXAMPLE_PROJECT",
        "SourceIds": [ "EXAMPLE_SOURCE_ID" ],
        "TokenSha256": "0000000000000000000000000000000000000000000000000000000000000000"
      }
    }
  }
}
```

No token generation, enrollment, or secret distribution is performed by this
API or this document. Enrollment and private credential handling remain
deployment responsibilities. Grants are loaded at startup; narrowing a grant
or rotating a credential requires restarting the API.

## Shared request rules

Restricted responses carry
`Memory-Workbench-Contract: memory-workbench-companion-v1` and
`Cache-Control: no-store`. Supply exactly one `Authorization: Bearer <token>`
header, where `<token>` is 64 hexadecimal characters. Requests must arrive over
a loopback connection. `GET /health` is allowed without a bearer token from
loopback; it does not establish readiness of any consumer workflow.

The grant's caller, project, owner scopes, and source IDs are exact values: they are not
trimmed or case-folded. Context requests must use one exact scope approved by the grant
(via either `?project=` or `?scope=`, never both). Submission `SubmittedBy` and `Project`
must match the grant's caller and an exact scope approved by the grant, and its evidence
`SourceId` must be in the grant. Submission references and stored memory references are
authorized recursively under the same grant **and the same exact scope** — even when a
grant approves both a project scope and an owner/personal scope, records and references
never cross between scopes. Each exact context is denied as a whole if any candidate,
memory or required reference falls outside that scope or its grant. For an
[opt-in ancestor read](#opt-in-ancestor-context), denial stops traversal.

Duplicate JSON properties are rejected. A submission request body is limited
to 64 KiB. Unexpected failures in restricted mode return a generic error
without internal exception details.

Source IDs and caller fields are scope assertions, not proof of source
authenticity or caller identity beyond possession of the bearer credential.
This credential grants memory access only; it does not grant owner authority,
instruction authority, execution authority, or permission to make owner
corrections.

## Endpoints

### `POST /api/discussions/revisions`

Send a UTF-8 JSON object with `project`, `threadId`, `expectedRevision`,
`submissionId`, `summary`, `sourceId`, `locator` and `submittedBy`. Use one
exact scope key, opaque stable identifiers and an attributed summary of
1–1200 characters. Preserve uncertainty and dissent in the summary. Keep raw
chat, secrets and hidden reasoning out of submissions. The bearer grant must
cover the scope and source, and its caller must match `submittedBy`.
The companion accepts up to 256 UTF-16 code units for a thread ID, 512 for
a source ID or locator, and 1200 for the summary. Queries and summaries can
contain tabs and line breaks. Other control characters and Unicode format
characters are invalid.

Use `expectedRevision: 0` to create a thread. For a correction, send the
current revision and a fresh submission ID. The grant must cover the current
revision's source, and the caller must match its submitter. HTTP 200 returns `project`,
`threadId`, the positive integer `revision` and `submissionId`. Retry an
uncertain write with the identical body to recover its original receipt.
A stale expected revision or conflicting reuse of a submission ID returns
HTTP 409. A retired thread rejects new revisions. Forgetting removes the history
and invalidates old receipts for that thread. For operator controls and the
joint trial fixture, see [discussion lifecycle](discussion-lifecycle.md).
Discussion history is stored separately from ordinary knowledge.

### `POST /api/discussions/recall`

Send `project`, an ephemeral `query` of 1–500 characters and an integer
`limit` of 1–3. HTTP 200 returns the exact `project` and an `items` array.
Each item contains `threadId`, `revision`, `summary`, `sourceId`, `locator`,
`updatedAtUtc` (an ISO UTC timestamp) and `reason` (a short retrieval
explanation). Lexical ranking considers current revisions visible under the
grant. The producer returns as many of the top matches as fit the requested
limit and the companion's 32 KiB JSON response budget. An empty array signals
abstention. If the highest-ranked match alone exceeds the byte budget,
recall returns HTTP 413. The producer and consumer can use
the [synthetic v1 fixture](../fixtures/discussions/discussions-v1.json).

Restricted hosts default to PostgreSQL lexical recall. To enable experimental
semantic recall, set both `DiscussionRecall:Embedding:PythonExecutable` and
`DiscussionRecall:Embedding:ModelDirectory` to absolute local paths. The
worker requires trusted Python with NumPy, ONNX Runtime and Tokenizers. It
runs the bundled inference code offline on CPU. It checks each of the four
assets against its pinned SHA-256 before loading it from bytes. The tested platform is Linux x86-64.

Lexical matches take priority. For at most 32 authorized current heads the
worker encodes each text separately, using BGE’s CLS vector and cosine
similarity with a floor of 0.70. If no candidate reaches that floor, the host
can verify its single best nonlexical candidate with cosine of at least 0.50.
The QNLI question-answerability model must return a raw logit of at least
3.0. Overlength embeddings (more than 256 tokens) contribute a zero vector,
and overlength verifier pairs abstain. The host can reuse one in-memory batch
of summary vectors for the
exact project, source grant set and ordered current revisions and summaries.
Worker replacement clears the batch. The database supplies current heads
before inference and confirms them afterward. There is no persisted index.

The first eligible request starts the worker in the background. Cold startup,
contention, invalid artifacts and inference timeout use lexical recall. One
batch runs at a time. The worker has 5 seconds to initialize and 195 ms to
answer a batch. A late frame holds the slot until it drains or the 300 ms
worker cutoff terminates it. The repository budgets 220 ms from entry through inference
and 235 ms including database reads. If it cannot confirm the current heads
before the deadline, it abstains. Caller cancellation propagates.

The following commands reproduce the local model and disposable evaluation
from the repository root. They require a .NET 11 SDK, Docker, uv, local Python
3.12, curl and PostgreSQL client tools for the backup tests. Model assets and the environment live under ignored `.local/`.

```bash
mkdir -p .local/bge
base=https://huggingface.co/Xenova/bge-small-en-v1.5/resolve/ea104dacec62c0de699686887e3f920caeb4f3e3
curl -fsSL "$base/onnx/model_quantized.onnx" -o .local/bge/model.onnx
curl -fsSL "$base/tokenizer.json" -o .local/bge/tokenizer.json
base=https://huggingface.co/cross-encoder/qnli-distilroberta-base/resolve/7dd04ee0a6040c06fb381ad7edcb8585f4d937fd
curl -fsSL "$base/onnx/model_quint8_avx2.onnx" -o .local/bge/verifier.onnx
curl -fsSL "$base/tokenizer.json" -o .local/bge/verifier-tokenizer.json
uv venv --python 3.12 .local/venv
uv pip install --python .local/venv/bin/python numpy==2.5.5 onnxruntime==1.23.2 tokenizers==0.22.1
export MEMORY_WORKBENCH_TEST_EMBEDDING_PYTHON="$PWD/.local/venv/bin/python"
export MEMORY_WORKBENCH_TEST_EMBEDDING_MODEL="$PWD/.local/bge"
OPENBLAS_NUM_THREADS=1 "$MEMORY_WORKBENCH_TEST_EMBEDDING_PYTHON" scripts/probe-local-embeddings.py "$MEMORY_WORKBENCH_TEST_EMBEDDING_MODEL"

(
  set -eu
  umask 077
  pw=synthetic-backup-test-password
  db=$(docker run --rm -d -e POSTGRES_PASSWORD="$pw" -p 127.0.0.1::5432 postgres:18.3)
  passfile=$(mktemp "$PWD/.local/pgpass.XXXXXX")
  trap 'docker rm -f "$db" >/dev/null; rm -f "$passfile"' EXIT
  address=$(docker port "$db" 5432/tcp)
  export PGPASSFILE="$passfile" MEMORY_WORKBENCH_BACKUP_TEST_PORT="${address##*:}"
  printf '127.0.0.1:%s:*:postgres:%s\n' "$MEMORY_WORKBENCH_BACKUP_TEST_PORT" "$pw" > "$passfile"
  export MEMORY_WORKBENCH_TEST_DATABASE="Host=127.0.0.1;Port=$MEMORY_WORKBENCH_BACKUP_TEST_PORT;Username=postgres;Password=$pw;Database=postgres"
  until docker exec "$db" pg_isready -q -h 127.0.0.1; do sleep 1; done
  dotnet test MemoryWorkbench.slnx -m:1 --logger 'console;verbosity=detailed'
)
```

The original three fixtures remain frozen regression suites. Independent v4,
v5 and v6 each require a paraphrase gain on that fixture, alongside zero wrong
citations, zero unavailable timed calls, preserved direct/scope/revision
outcomes and a 250 ms maximum measured restricted HTTP response time.
The 250 ms check includes database reads and HTTP handling. Cancellation
budgets are cooperative under OS or database stalls.

The initial MiniLM candidate recovered three additional original-suite
paraphrases but none on v4. BGE alone recovered eleven on the original
suites and passed fresh v5 but still added none on v4. On two independent
development sets, adding QNLI to BGE increased hits from 8 to 11 of 24,
with no false citations on 30 negatives. The strongest negative's verifier
logit for the top BGE candidate was 2.591. The final policy was frozen before
opening v6. Earlier fixtures are regression evidence for this final policy.

On the Linux x86-64 acceptance run (.NET 11.0.101, PostgreSQL 18.3),
the six fixtures contained 66 positive and 45 negative queries. Lexical
returned 24 correct citations from 24 emitted. Hybrid returned 44 from 44,
with 13 paraphrases and nine acronyms missed. The final blind v6 comparison
was 3/10 versus 7/10, with both arms abstaining on all nine negatives.
All 137 timed encoder/verifier operations were available. Warm hybrid HTTP
p50/p95/maximum were 13.74/48.00/65.20 ms. Lexical was 1.79/4.56/6.05 ms.
The first cold lexical response took 129.57 ms. A maximal 33-long-text batch
returned lexical control in 194.68 ms, and real caller cancellation returned
in 20.24 ms with subsequent recovery.

The four assets total 121,105,974 bytes. The standalone development probe
measured 925 ms to readiness, 2.844 s of child CPU for startup and the probe,
and 403,592 KiB peak child RSS. Its 33-short-text uncached batch took 304 ms
without the host cutoff. The request deadline deliberately allows lexical
fallback when an uncached batch is too expensive. Under contention, earlier
worker versions discarded the initialized process on slow frames. The final
bounded drain retains valid late replies for the same authorized snapshot.

### `GET /api/context?project=<exact-scope>` (or `?scope=<exact-scope>`)

Returns the composed context for one exact approved project scope or explicit
owner/personal scope (`owner:<exact-owner-id>` or `personal`), using the project-context
response shape with `scopeKind` (`Project` or `Owner`). Alongside current context, the response includes a
`supersededMemories` array of same-scope historical claim records that
preserve the original rationale and provenance after correction. These entries
are never current and must never be used as a basis to avoid abstaining when
current context is absent. An expired superseded claim remains superseded; it
is not relabeled stale. The query must contain only one `project` or `scope` parameter.
The default read is exact. Only the explicit HTTP option below follows configured project links.

[Local owner decisions](owner-correction.md) take precedence over conflicting
claims, including reviewed imports. The reader authorizes the full scope and
resolves precedence before filtering or limiting. A dated transition retains
the predecessor in `supersededMemories` with `effectiveUntilUtc`. A false
attribution stays in the operator audit only. Withdrawal removes the chain
from recall. Matching claims remain protected across new sources and IDs.
Unrelated claims retain normal admission. Discussion recall also checks this
boundary before returning summaries. Each ancestor applies its own decisions.

Optional `query` accepts 1–200 printable characters and ranks matching memories within the exact scope, with a case-insensitive substring fallback for identifiers. Optional `limit` accepts 1–50. Filter using 1–5 `tag` values, either repeated (`?project=example&tag=aspire&tag=network`) or comma-separated; all requested tags must match. Tags are trimmed, lowercased and deduplicated, and normalized values must match `^[a-z0-9][a-z0-9._-]{0,31}$`. Query or tags returns matching memories only; limit alone preserves candidate findings. Matching active owner corrections rank first. With a limit but no query, the remaining memories are ordered newest first. Abstention on a focused request means no matching current memory, not necessarily an empty scope. `totalAvailableCount` counts eligible matching memories across buckets and `truncated` indicates that the limit omitted memories.

The restricted query reads at most 101 candidates and 101 memories before
checking the combined count. This scope-wide count cap and source/reference authorization are applied before query, tag, or limit filters, so filtering cannot bypass them. If that count exceeds 100, it returns a bodyless
`413 Content Too Large`. It also returns bodyless `413` if the serialized UTF-8
JSON response exceeds 256 KiB. The API does not paginate this response. The optional memory limit can truncate the returned memories.

#### Opt-in ancestor context

Set `ScopeHierarchy` at startup. For example, the following configuration
fragment links two synthetic projects.

```json
{
  "ScopeHierarchy": [
    { "Child": "Orchard", "Parent": "Shared tools" }
  ]
}
```

Each child has at most one parent. Keys are exact, case-sensitive project
names without surrounding whitespace. Owner and personal scopes stay separate.
Startup rejects duplicate children, self-links, cycles and chains longer than
eight ancestors. Names, paths, Git remotes and local project mappings never
create links. Restart after configuration changes.

In restricted mode, add the following property to the existing grant for
`Orchard`. Every reachable ancestor needs its own entry and source list.
The primary grant still controls the child. These additional permissions
apply only to inherited HTTP context and confer no direct read or write access.

```json
{
  "InheritedProjects": [
    { "Project": "Shared tools", "SourceIds": ["synthetic-tools"] }
  ]
}
```

Request `GET /api/context?project=Orchard&includeAncestors=true`. The response
has a `local` exact context and an `inherited` array of exact contexts, nearest
parent first. Each includes its own `project`, counts, abstention and history.
Records retain their original project, evidence and provenance. Filters and
ranking apply within each scope. The memory limit is shared, starting with
local matches. Omitting the flag or passing `false` preserves the original
response. Duplicate flags and values other than lowercase `true` or `false`
return 400. MCP, submissions, corrections and maintenance stay exact.

A restricted expanded read checks all candidate and memory sources and
same-scope references independently at each hop, even for filtered requests.
A missing permission, failed check or scope too large to authorize (over 100
records) denies that scope. A denied child returns bodyless 403. A denied
ancestor ends traversal silently, excluding it and everything above it.
An empty authorized scope can be traversed. More than 100 records combined
across authorized scopes before filtering, or a final response over 256 KiB,
returns bodyless 413. Standalone development has no companion access controls
or companion size caps.

### `POST /api/memory/submissions`

Accepts a JSON `AgentMemorySubmission` with required fields `SubmissionId`,
`Project` (an exact project scope or explicit `owner:<exact-owner-id>` / `personal` scope),
`Text`, `SubmittedBy`, `Kind`, and `Evidence`; `Evidence` requires
`SourceType`, `SourceId`, and `Locator`. Optional fields are `ScopeKind` (`Project` or `Owner`,
validated against `Project` when present), `Sha256` on
evidence, `Uncertainty`, `RelatedMemoryId`, `VerificationOutcome`, and
`ValidUntilUtc`, and `Tags` (0–5 normalized tags). Optional `FactKey` is a single normalized slug.
It can identify a conflict but cannot authorize a fact. Enum values use their string names. The submission scope,
caller and evidence source must match the grant. Owner/personal scope submissions
remain `AgentObservation` / `Unverified` and never establish owner authority,
inferred preferences, instructions, or permissions. A stable submission ID with
the same payload in the same scope is idempotent; reusing it with a different payload returns a
conflict.

The record and its maintenance job commit in one transaction. A successful
request returns `202 Accepted` with the submission outcome and a `Location`
value. That location points to `/api/memory/{id}`, which is outside the
restricted route allowlist. Keep the memory ID and reconcile through
`GET /api/context`. After a lost response, retry with the same submission ID
and identical payload.

A `403` may also occur after a submission was retained if the resulting memory
or its provenance references fail the grant check. Without a response payload
containing the `Memory` receipt, treat whether the write occurred as unknown.
Resolve the scope/policy issue, then retry only the same submission ID and
identical payload; idempotency prevents a duplicate record.

## Status meanings

| Status | Meaning |
| --- | --- |
| `200 OK` | Discussion recall or revision submission succeeded, including an identical retry. |
| `202 Accepted` | Submission is stored and maintenance was queued. |
| `400 Bad Request` | Query shape, JSON, or submission fields are invalid. |
| `401 Unauthorized` | Bearer credential is absent, malformed, or unrecognized. |
| `403 Forbidden` | Request is non-loopback, route is not allowed, or grant scope/reference checks fail. A post-write provenance denial does not prove that no record was stored. |
| `409 Conflict` | The submission ID already exists with a different payload, or the expected discussion revision is stale. |
| `413 Content Too Large` | Context count/serialized response limit or submission body limit exceeded. Context limit responses are bodyless. |
| `5xx` | The request failed or its response could not be completed. Retry the identical submission to resolve an uncertain outcome. |

## Deployment boundary and excluded routes

Deployment remains unaccepted. The listener must be explicitly configured for
loopback. The request connection's remote-loopback check is not server
authentication, TLS, or protection from an unrestricted process running under
the same user ID. Do not run an unprotected API instance against the same
database alongside a restricted instance. Do not copy keys between agents or
perform private grant enrollment as part of consumer integration. The default exact read’s count
limit `413` is evaluated before source authorization and can disclose coarse
project occupancy (more than 100 records) versus `403`, though it returns no
records or provenance text. The integrator accepts this only for the
experimental synthetic slice; it is not suitable for protected private
deployment, and the API does not promise uniform nondisclosure of metadata.

Restricted mode has a closed route allowlist. By default, only the four REST
endpoints above and loopback `GET /health` pass the middleware. A grant can
explicitly enable the read-only MCP opt-in below. Admin, UI/static-file, import,
diagnostic, and other API routes are unavailable in restricted mode, even when
a valid companion bearer is supplied. Agent-memory deletion is not implemented;
source-archive deletion is a separate feature and does not delete agent memory.

## Opt-in read-only MCP

An existing restricted grant can set `ReadOnlyMcp=true` to expose only
`get_project_context` at `POST /mcp`. Omission or boolean `false` keeps MCP closed;
malformed values fail startup. This changes MCP exposure only: existing REST
submission permissions remain unchanged. Standalone MCP retains its existing tools.

For MCP, `tags` is a JSON array in the tool arguments; REST uses `tag` or `tags` query-string parameters, repeated or comma-separated. The unrestricted `GET /api/memory/search` also accepts `tag` or `tags` query-string parameters, repeated or comma-separated; all normalized tags must match. This search endpoint is not available in restricted mode.

MCP and REST share project/source/reference/count/canonical-byte enforcement. MCP
also budgets its duplicated text/structured JSON-RPC representation and stateless
SSE framing, so it can reject a context that fits REST. Tool denial uses
`isError=true` with a fixed status category and no structured context; it never
returns successful abstention for denied or oversized data. See
[ordinary Codex setup and exact bounds](codex-companion.md). Protocol tests do not
claim a new live Codex model acceptance run.
