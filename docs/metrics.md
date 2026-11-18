# API and worker metrics

Memory Workbench exports metrics through OpenTelemetry using OTLP/HTTP protobuf.
The workstation development target is the existing standalone Aspire receiver at
`http://127.0.0.1:4318/v1/metrics`. Memory Workbench does not start or manage that
receiver.

## Launch and configuration

The normal `./scripts/run-local.sh` path starts the AppHost, which enables metrics
for both child services and supplies the shared receiver endpoint. Direct API and
worker hosts default to disabled, keeping isolated test hosts independent of the
workstation receiver.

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

`./scripts/run-local.sh --disposable` uses the same AppHost and services with a
fresh PostgreSQL volume. It requires existing local Dapr tools and explicitly
supplied private configuration; it skips shared Dapr initialization and persistent
user-secret access. The required environment variables are:

- `Disposable__PostgresPassword`: an ephemeral password injected privately.
- `Disposable__ResourcesPath`: a private directory containing Dapr components
  backed by a disposable state store.
- `Disposable__PlacementHostAddress` and `Disposable__SchedulerHostAddress`:
  endpoints of the disposable Dapr system services.
- `Disposable__Namespace`: a namespace unique to the disposable run.

Prepare and own those dependencies before launch. Missing settings fail rather
than falling back to product state. This option does not make an arbitrary supplied
component file or dependency disposable: verify its destinations and resource
ownership before sending data, and remove only resources created for the run.

## Measurements and privacy

| Instrument | Type and unit | Meaning |
| --- | --- | --- |
| `mwb.http.requests` | Counter, requests | Observed HTTP requests, including rejected and failed requests |
| `mwb.http.duration` | Histogram, seconds | Elapsed HTTP request processing time |
| `mwb.maintenance.attempts` | Counter, attempts | Maintenance executor invocations, including reused existing runs and failures |
| `mwb.maintenance.duration` | Histogram, seconds | Elapsed time for an individual maintenance executor invocation |

Service identities are `memory-workbench-api` and `memory-workbench-worker`.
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
an audit of unique applied changes or end-to-end workflow latency. Dapr can retry
activities; an invocation that returns an existing run is distinguished from a
result returned through maintenance execution. Specifically, `reused` means the
initial completed-run lookup found a result; `returned` means execution returned
a result. A concurrent repository retry can still reuse work on the latter path,
so neither label proves that this invocation uniquely applied a change.
Instrumentation belongs at the executor boundary, outside replayed workflow
orchestration.

Export uses the SDK's bounded background reader. Receiver availability does not
decide whether an API operation, transaction or workflow succeeds. Metrics can be
lost when export fails or a process exits abruptly; no durable telemetry queue is
provided.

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
