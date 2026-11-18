# Accepted-work recovery

The worker can reconcile and redispatch captured review decisions and bounded
memory-maintenance requests from Marten/PostgreSQL when Dapr state is missing or
uncertain. This is a local operational facility within the selected
Aspire/Dapr/Marten stack. It does not establish full application readiness,
restore a deployment, or replace the [inspection-only backup procedure](backup-restore.md).

## What is recoverable

Accepted review requests retain the exact archive, candidate, final decision,
reviewer, workflow identity/version and payload hash. Maintenance requests retain
the exact memory, project, attempt, item budget, workflow version and payload
hash. Reusing an identity with a different payload is a conflict. Initial memory
submission and its maintenance intent are committed atomically; dispatch happens
after capture. A runtime acknowledgement alone does not prove that database
effects were applied.
A stored request or receipt preserves the original actor and provenance; it
does not confer owner approval, source permission or execution authority.

Recovery reconciles database evidence before dispatch and after dispatch. Review
application requires the matching decision and review history; maintenance
application requires matching Curator and Verifier phase records. A deleted
source makes its pending review obsolete rather than recreating it. Uncertain
runtime inputs, conflicting effects and unsupported workflow contracts are
reported rather than guessed. Recovery can recreate supported missing workflows
and retry failed or terminated workflows using the captured request.

This coverage begins with durable request capture. Pre-capture or Dapr-only work
cannot be reconstructed from an acknowledgement, guessed reviewer, default
budget, or current workflow status. `legacyCoverage` remains `NotEstablished`,
including when every request in a selected batch has been applied. Repeating
recovery does not claim exactly-once paid model calls; the current deterministic
maintenance implementation does not establish that guarantee for future providers.

## Bounded local request

Use the worker's `POST /internal/recovery/accepted-work` only in an explicitly
selected, authorized local environment. The route checks the remote address is
loopback; it does not establish authenticated owner authority. Do not expose or
proxy it to untrusted callers. There is no companion recovery route or additional
companion grant. This procedure grants no provider access or new permissions.

Example JSON body (synthetic project placeholder):

```json
{
  "project": "synthetic-recovery-example",
  "maxItems": 25,
  "afterGeneration": 0,
  "cutoffGeneration": null
}
```

`project` selects one exact project. `maxItems` must be 1–100 (default 100),
`afterGeneration` must be nonnegative (default 0), and an explicit cutoff must be
between the cursor and current capture generation. Omitting the cutoff fixes it
to the capture generation observed at the start of the call.

For each subsequent page, retain the returned `cutoffGeneration` and pass
`nextAfterGeneration` as `afterGeneration`. This bounds one sweep even while new
requests arrive. `endGeneration` records the later capture generation;
`ConcurrentIngress` means capture advanced beyond the fixed cutoff and another
sweep is needed to cover those requests.

## Reading the result

The response includes `scanned`, `remaining`, `applied`, `queued`, `obsolete`,
`conflicts`, `legacyCoverage`, `incompleteReasons`, and the generation/cursor
fields. `scanned`, `applied`, `queued` and `obsolete` describe this invocation.
`remaining` counts pending requests for the exact project at or below the cutoff.
`conflicts` is the larger of the invocation's conflict count and the count of
persisted conflicting requests for that project at or below the cutoff, including
conflicts recorded by earlier calls; it is not a sum or an invocation-only count.

- `applied` means matching durable database effects were established.
- `queued` means dispatch returned but application was not yet established.
- `obsolete` means a source deletion made the review inapplicable.
- `conflicts` means a request, runtime payload or effect could not safely agree.
- `incompleteReasons` preserves limits such as missing targets, unsupported
  versions, runtime unavailability or uncertain dispatch, pending application,
  concurrent capture and unestablished legacy coverage.

An HTTP success or null `nextAfterGeneration` is not a completion certificate.
The cursor can reach the end while earlier requests remain pending. After queued
work has had an opportunity to apply, start again at `afterGeneration: 0` to
reconcile it; preserve a cutoff when checking the same bounded sweep. Inspect
conflict and incomplete reasons before treating captured work as recovered.
`LegacyCoverageNotEstablished` remains even when `remaining` is zero.

## Backup and acceptance boundary

A PostgreSQL snapshot can contain captured requests and applied effects, but
excludes Dapr queue/history state. The backup manifest remains
`CommittedDatabaseDataOnly` with `workflowRecovery: "NotEstablished"`; the
backup and restore scripts neither activate the application nor call recovery.
Later commits, corrections, deletions and tombstones are outside an older
snapshot. Running this operation against a separately authorized environment
does not recover those later changes or certify schema compatibility, deployment
configuration, external evidence, legacy coverage or full application readiness.

Implementation references: [request contracts](../src/MemoryWorkbench.Persistence/AcceptedWorkRequest.cs),
[capture and reconciliation](../src/MemoryWorkbench.Persistence/AcceptedWorkRepository.cs),
[bounded recovery](../src/MemoryWorkbench.Worker/AcceptedWorkRecovery.cs),
[runtime gateway](../src/MemoryWorkbench.Worker/AcceptedWorkWorkflowGateway.cs),
and [worker routes](../src/MemoryWorkbench.Worker/Program.cs).
