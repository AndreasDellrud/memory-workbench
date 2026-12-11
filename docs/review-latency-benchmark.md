# Local review latency

Run from the repository root with .NET 11, Node.js 22 or later, and Docker.

```sh
node scripts/benchmark-review.mjs
```

The runner publishes the API in Release mode, starts a new PostgreSQL 18 container with a random password and an automatically assigned loopback port, and binds the benchmark API to its own loopback port. It supplies its own connection string and uses only synthetic fixtures. It removes the container, database volume, and published API after the run. There is no database connection argument.

After one warm-up, the runner sends five single-decision requests and five bursts of ten concurrent POSTs against one source per burst. Each group varies the delay after import across 0, 100, 225, 350, and 475 ms to sample different phases of the worker's idle poll. The PostgreSQL probe saves the enqueue transaction ID on each job insert. The enqueue and history commit timestamps establish queue-to-Marten latency without HTTP polling granularity. The first enqueue to last history commit captures the full burst, including serialization between decisions. The last part of the write is measured from the repository's `ReviewedAtUtc` timestamp to the history commit.

The runner exercises the JavaScript review function from the served page with a small DOM shim and the real HTTP API. The shim records each submission's banner messages and uses the function's actual timers and candidate polling. It measures from the 202 response to the first read showing the saved decision. It does not measure browser layout or the contention between concurrent submissions for the shared banner.

## December 11, 2026 measurements

Release build on the local workstation with PostgreSQL 18.7, .NET SDK 11.0.100, and Node.js 26.13.1. All times are in milliseconds.

| Measurement | Samples | Min | Median | Max |
|---|---:|---:|---:|---:|
| Single review from queue commit to history commit | 5 | 142 | 403 | 519 |
| Individual review in a burst from queue commit to history commit | 50 | 180 | 428 | 743 |
| Ten-review burst from first queue commit to last history commit | 5 | 523 | 728 | 907 |
| Ten-review burst from first to last history commit | 5 | 287 | 356 | 376 |
| Single review from 202 to first saved UI observation | 5 | 508 | 512 | 1,028 |
| Individual review in a burst from 202 to first saved UI observation | 50 | 504 | 518 | 1,039 |

The final write from `ReviewedAtUtc` to commit took 2–21 ms across all samples. The UI confirmed every measured decision after one or two polls. The deliberately delayed decision displayed the queued fallback after 12 polls and 6.06 seconds.

## Cause and service target

The November 15, 2026 live acceptance recorded roughly 15–25 seconds per decision for ten rapidly queued reviews. The previous Dapr V2 workflow consumed one buffered external event at a time, scheduled a review activity, then scheduled a separate pending-count activity before waiting for the next event. Commit `39dd71d` removed that serial orchestration path and switched to the in-process PostgreSQL worker. The old path and historical timing point to workflow orchestration as the dominant source of the old delay. The historical run did not capture a trace that could attribute the delay separately to the Dapr scheduler, actor reminders, or activity dispatch.

The current worker polls every 500 ms while idle and immediately looks for more work after a successful claim. At the 0, 100, 225, and 350 ms submission offsets, single-review latency fell from 495 to 403, 261, and 142 ms. At 475 ms it returned to 519 ms, consistent with the queue commit just missing a worker poll. In a separate run of the same review path from commit `87d4c25`, the 475 ms offset still caught the poll and took 34 ms. The current dominant wait for an idle worker is the time to its next poll. Once the first burst decision committed, the nine remaining decisions committed within 287–376 ms total. [Worker loop](../src/MemoryWorkbench.Api/Jobs/DurableJobWorker.cs) · [Queue claim](../src/MemoryWorkbench.Persistence/DurableJobQueue.cs)

Use **2 seconds from durable enqueue to the last commit** as the local target for one review or a burst of ten from one source, on a warmed, healthy instance with an otherwise idle queue. Budget **3 seconds from 202 to saved confirmation** for the UI, including its 500 ms polling cadence. These targets are for the isolated local workload. Maintenance, an existing backlog, retry backoff, or slow storage can extend processing.

The UI shows a queued message on 202 and confirms success only when the candidates endpoint returns the requested persisted decision. It polls up to twelve times at 500 ms plus each request's round-trip time. If the decision is still pending, the banner leaves the review queued and tells the operator to refresh the source. An identical HTTP replay after persistence returns 200 with the saved decision. [Review UI](../src/MemoryWorkbench.Api/wwwroot/index.html) · [Review endpoint](../src/MemoryWorkbench.Api/Program.cs)

## Durability and replay

The runner adds a trigger to delay a separate test review inside the history transaction, waits for the UI to report that the review is still queued, and kills the API while the transaction is in progress. It checks that the durable receipt and job remain and that no history row committed. On restart, the worker finishes the review, the source reaches `Reviewed`, and exactly one history row exists per candidate. The runner then re-inserts a copy of the original job to simulate redelivery after commit. The worker consumes it without changing the saved timestamp or adding history. The runner also checks that an identical HTTP replay returns the original timestamp and a conflicting replay returns 409. [Review persistence](../src/MemoryWorkbench.Persistence/WorkbenchRepository.cs) · [Benchmark](../scripts/benchmark-review.mjs)
