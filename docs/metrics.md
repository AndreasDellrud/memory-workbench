# API and maintenance metrics

Memory Workbench exports metrics through OpenTelemetry using OTLP/HTTP protobuf.
The workstation development target is the existing standalone Aspire receiver at
`http://127.0.0.1:4318/v1/metrics`. Memory Workbench does not start or manage that
receiver.

## Launch and configuration

The normal `./scripts/run-local.sh` path starts the AppHost, which enables metrics
for HTTP and background maintenance in the API process and supplies the shared
receiver endpoint. Direct API hosts default to disabled.

Disable export for an AppHost/run-local session:

```bash
Metrics__Enabled=false ./scripts/run-local.sh
```

Override the destination with a complete OTLP metrics URL:

```bash
Metrics__Endpoint=http://127.0.0.1:14318/v1/metrics ./scripts/run-local.sh
```

For direct service launches, explicitly set `Metrics__Enabled=true` and
`Metrics__Endpoint` to the complete metrics URL. The exporter uses HTTP/protobuf;
the path is not appended a second time. These dedicated settings take precedence
over Aspire's generic OTLP endpoint. Disabled export remains disabled when generic
OTel environment settings are present.

The SDK exports every 10 seconds with a 5-second export timeout. When enabled,
the endpoint must be an absolute HTTP(S) URI without credentials, a query string
or fragment. Disabled export does not require an endpoint.

### Disposable validation

Set `Disposable__PostgresPassword` to an ephemeral password and run
`./scripts/run-local.sh --disposable`. Aspire starts dedicated PostgreSQL
without the named persistent volume and skips the persistent user secret.

## Measurements and privacy

| Instrument | Type and unit | Meaning |
| --- | --- | --- |
| `mwb.http.requests` | Counter, requests | Observed HTTP requests, including rejected and failed requests |
| `mwb.http.duration` | Histogram, seconds | Elapsed HTTP request processing time |
| `mwb.maintenance.attempts` | Counter, attempts | Maintenance executor invocations, including reused existing runs and failures |
| `mwb.maintenance.duration` | Histogram, seconds | Elapsed time for an individual maintenance executor invocation |

Both HTTP and background maintenance metrics use the `memory-workbench-api` service identity.
Measurement dimensions use fixed operation, result, role and outcome categories.
Unknown operations collapse into a fixed fallback. Project, source, memory,
workflow and request IDs, paths, query strings, source text, exception messages,
headers and credentials are not dimensions. The dedicated provider exports only
the selected metrics, with no log or trace exporter or trace exemplars.

HTTP dimensions are `operation` and `result`; maintenance dimensions are `role`
and `outcome`. Maintenance roles are `curator`, `verifier` or `other`; outcomes
are `returned`, `reused`, `failed` or `cancelled`. HTTP operations identify health,
project context, memory submission and maintenance scheduling, with `other` for
the remaining requests. Result categories distinguish accepted, successful,
denied, missing, conflicting, oversized, client-error, server-error and cancelled
requests without retaining request-specific values.

Maintenance measurements describe process-local execution attempts. They are not
an audit of unique applied changes or end-to-end job latency. The queue can retry
jobs. An invocation that returns an existing run is distinguished from a
result returned through maintenance execution. Specifically, `reused` means the
initial completed-run lookup found a result; `returned` means execution returned
a result. A concurrent repository retry can still reuse work on the latter path,
so neither label proves that this invocation uniquely applied a change.
Instrumentation records executor invocations across job replays.

Export uses the SDK's bounded background reader. Receiver availability does not
decide whether an API operation, transaction or workflow succeeds. Metrics can be
lost when export fails or a process exits abruptly; no durable telemetry queue is
provided.

## Context retrieval statistics

The local `GET /api/memory/stats?days=30` endpoint adds a `retrievalQuality`
summary for all time, each scope, and each UTC day. `recentRetrievalQuality`
covers the requested window of 7–90 UTC days including today. The default is
30 days. All-time and per-scope summaries cover the full retained history.

`sampleCount` counts instrumented successful REST and MCP context responses,
including abstentions. A query or tag filter increments `filteredCount`; all
other reads increment `unfilteredCount`. A limit alone leaves a read unfiltered.
`truncationRate` divides `truncatedCount` by `sampleCount` and is zero for an
empty sample. Earlier retrievals still contribute to the existing totals.

`approximateLatencyP50Ms` and `approximateLatencyP95Ms` use nearest ranks from
a bounded histogram of elapsed context processing time. Values report bucket
upper bounds with one-millisecond precision through 10 ms and wider buckets
above 10 ms. Each is null until a sample is available.

`emptyScopeAbstentionCount` includes unfiltered reads without current findings
and filtered reads of scopes without records. `emptyFilterAbstentionCount`
covers a filtered read of a populated scope whose result contains no current
finding. `memoryLimitAbstentionCount` counts limits that omit every current
finding from an abstaining result. For a standalone filtered miss, the
background writer checks exact-scope existence after the response. A concurrent
record change can affect that classification. Stats updates are best effort and
can be lost on overflow, shutdown, or a write failure.

## Validation and acceptance

Implementation and validation are tracked in `mwb-6vq`. Automated checks,
producer export evidence, independent sink inspection and manual owner acceptance
are distinct. The paired AgentOS read is coordinated
in `agentos-gwc`, using disposable data and a restricted loopback API. Its known
dependency failure must affect only the disposable producer.

On 2026-11-18, the normal run-local/AppHost path with disposable dependencies
accepted a synthetic observation (HTTP 202), completed its Curator and Verifier
activities, and returned scoped context (HTTP 200). Both child processes used the
dedicated metrics endpoint despite Aspire injecting a different generic OTLP
endpoint. Evelyn independently inspected retained SQLite points and the
authenticated browser dropdown in the same dashboard as `agentos-host`:
both MWB service identities, HTTP counters/durations,
maintenance counters/durations for both roles, and accepted submission/scheduling.
That shared-sink readback is recorded in AgentOS `agentos-gwc`. Andreas did not
manually inspect those points in this turn; his manual acceptance remains distinct.

After successful work completed, only the disposable PostgreSQL container was
stopped. OrangeElk ran one real-client context GET, with no retry, and reported
HTTP 500 classified as unavailable. AgentOS receiver readback (Agent Mail 912)
identified these stored measurements:

| Side | Receiver point | Count | Duration |
| --- | --- | --- | --- |
| AgentOS caller | 66 | 1 | 15.1449934 s |
| MWB `project_context` / `server_error` | 68 | 1 | 15.087657 s |

The difference is 57.3364 ms; it is an elapsed-time difference, not an attribution
of network or exporter cost. Caller force-flush after return took 22.8 ms and was
reported separately. The request exercised the existing generic error response;
no fault endpoint or special response mapping was added.

Validation included 151 passing tests against a fresh PostgreSQL database, with
three backup tests skipped because their separate opt-in harness was not enabled.
After a test-only coverage repair, seven exporter configuration cases passed in a
fresh process with hostile generic and signal-specific OTel environment settings.
The repaired tests subscribe a foreign meter before checking its exclusion, check
forbidden tags and trace exemplars, and inspect the serialized OTLP payload through
a fake transport. Independent source review found no remaining material issue
(Agent Mail 900 and 911); it did not independently rerun the worker's tests.

After the probe stopped and the final export window elapsed, the operator stopped
the owned AppHost and removed trial and test containers, anonymous volumes,
credentials, private configuration and raw logs. Root independently matched the
15 source and four binary hashes and verified that eight recorded processes,
five containers, three volumes and 13 ports were absent. The shared receiver
remained reachable; the operator's before/after comparison found all 18
pre-existing containers unchanged. Sanitized receipts and the source/binary
manifest remain at `/tmp/mwb-6vq-tests`, referenced by the Beads handoff. The trial
URL and credential-file reference are retired.

An initial unfiltered Aspire diagnostic printed disposable PostgreSQL and
AppHost setup credentials in operator tool output. It did not expose product
credentials or the companion bearer token. Subsequent diagnostics were sanitized;
the temporary resources and credentials were invalidated by teardown. Full
diagnostic/environment dumps must be filtered before display, not after capture.

The implementation follows the official
[.NET OpenTelemetry guide](https://learn.microsoft.com/dotnet/core/diagnostics/observability-otlp-example)
and the repository's pinned OpenTelemetry packages. The standalone Aspire
dashboard is a development visualization tool; this integration does not establish
production monitoring, retention or alerting.
