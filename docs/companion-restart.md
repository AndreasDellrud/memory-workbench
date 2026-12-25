# Disposable companion restart checks

Run from the repository root on Linux with the pinned .NET SDK, Node 22 or newer,
Docker and a local `postgres:18.3` image. Use a private writable `TMPDIR`.
The script starts its own loopback database and API, generates credentials and
isolates home, logs and state under scratch. It uses only the synthetic discussion
fixture. Each invocation gets a fresh database and cleans up on normal exit or
assertion failure.

```bash
: "${TMPDIR:?Set a private scratch directory}"
api="$(mktemp -d "$TMPDIR/mwb-api.XXXXXXXX")"
dotnet build src/MemoryWorkbench.Api -m:1 -o "$api"
env -u AGENTOS_CLI_DLL node tests/companion-restart.mjs "$api"
```

The default run writes a revision, restarts the process six times against the
same database and checks the first authorized HTTP recall and its repeat each
time. It also checks unrelated queries, competing threads, correction, forgetting
and stale replay. A missed first result fails the run. Timings are elapsed
milliseconds. The foreground budget is unchanged.

Restricted startup exercises storage and lexical lookup with no authorized
sources. The five-second cancellation request is cooperative. A storage failure
emits a sanitized warning and lets startup continue. On `/health`,
`recallWarmupAtStartup` records only that process's startup outcome
(`succeeded`, `failed` or `skipped`). Worker health determines current readiness.
A ready worker does not guarantee a recall hit after an outage.
The test host disables warmup for boundary tests with
`DiscussionRecall:WarmAtStartup=false`. The PostgreSQL restart test exercises
the default with `MEMORY_WORKBENCH_TEST_DATABASE` set to a disposable database.

## Optional CLI-first comparison

Use an absolute path to a prebuilt AgentOS CLI supporting `chat --compose-continuity`,
an executable scratch directory and `/usr/bin/python3`. The harness uses a fake
provider and fresh CLI state for each prompt. Set `baseline` to an absolute API
output directory built separately from the comparison revision. Relative
directory arguments resolve under `src/MemoryWorkbench.Api/bin` (default `build`).

```bash
: "${AGENTOS_CLI_DLL:?Export the absolute path to the CLI DLL}"
: "${baseline:?Set the comparison API directory}"
node tests/companion-restart.mjs "$baseline" --observe
node tests/companion-restart.mjs "$api"
```

The CLI makes the first lookup after restart, before any direct recall probe.
Record both revisions, first and repeated markers, and elapsed times including
CLI startup. The fake provider distinguishes original, corrected and peer text.
Unmapped ambiguity, forgotten content and a stopped listener must produce empty
markers. Use `--observe` only for comparison runs. It permits an empty cold
positive and skips the startup diagnostic assertion for older APIs. Wrong
matches and missed repeats still fail. No historical hit count is assumed.
