# Accepted-work recovery

The Memory Workbench API runs a background worker against the same
Marten/PostgreSQL database as the catalogue. Observation submission and its
maintenance job commit together. Source uploads and review decisions likewise
commit their jobs with the source or review receipt.

## Restart and cutover

The worker claims a job with PostgreSQL `FOR UPDATE SKIP LOCKED`. The claim
ends when its transaction commits, rolls back, or loses the connection.
A restarted worker can claim an interrupted job as soon as PostgreSQL releases
the lock. Maintenance uses stable attempt and role IDs. If Curator committed
before interruption, the restarted job reuses that run and continues to Verifier.
Review reuses an applied decision and its history. Failed execution attempts
remain in the queue with a delay of up to five minutes between retries. Inspect
the API log for failed attempts and `/health` for worker queue availability.

An operator-requested repository verification stores its exact project and item
budget in a standalone `VerifyScope` job. Its job ID is the run ID returned by
`POST /api/memory/verify`. After a restart, the worker can resume that job or
reuse its committed maintenance run. Assessments, transitions, and completion
commit together. An unavailable advisor or unmapped project can complete with
zero changes. To check again, queue another run through **Verify scope**.

The first poll after startup checks PostgreSQL for older archived or processing
sources and pending review or supported maintenance receipts. It queues missing
jobs for that work. Sources with candidates awaiting human review remain ready
for a decision. A deleted source makes its pending reviews obsolete. Recovery
uses the captured request identity and payload, including reviewer, scope and
maintenance budget. Work that was recorded only in the former Dapr runtime
cannot be reconstructed from PostgreSQL, so `legacyCoverage` remains
`NotEstablished`.

## Bounded local request

Use the API's `POST /internal/recovery/accepted-work` only in an explicitly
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
- `queued` means the request was queued in PostgreSQL and application is still pending.
- `obsolete` means a source deletion made the review inapplicable.
- `conflicts` means captured request or effect evidence conflicted.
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

A PostgreSQL snapshot includes committed jobs, captured requests and effects.
The [backup and inspection restore](backup-restore.md) procedure leaves the
restored jobs idle. Later commits, corrections, deletions and tombstones remain
outside an older snapshot.

Implementation references: [request contracts](../src/MemoryWorkbench.Persistence/AcceptedWorkRequest.cs),
[capture and reconciliation](../src/MemoryWorkbench.Persistence/AcceptedWorkRepository.cs),
[PostgreSQL queue](../src/MemoryWorkbench.Persistence/DurableJobQueue.cs),
and [bounded recovery](../src/MemoryWorkbench.Api/Jobs/AcceptedWorkRecovery.cs).
