# Synthetic workstation MCP profile

This profile provides a stable local restricted reader for ordinary Codex. It is a
separate synthetic database and credential grant. It does not enroll private
sessions, reuse the product database, run maintenance workflows or establish
protected-deployment acceptance. AgentOS owns shared Codex registration; Workbench
owns its API build, service and database lifecycle.

## Installed workstation evidence — 2026-11-25

GoldenOriole installed revision `39558bade2ba7b60b834d782491a21821739b71f`
using the repository's SDK policy, which resolved to `10.0.404`. The API feature
was accepted in `e6d52b1`: 173 automated tests passed, with three unrelated backup
harness opt-ins skipped. Independent source review found no remaining material
issue; the reviewer did not rerun the tests or operate the service.

At 21:25–21:26 UTC, a network MCP client initialized, listed only
`get_project_context`, and read the exact synthetic project below. The empty
profile returned an explicit abstention. Missing and incorrect credentials
returned HTTP 401; another project and direct invocation of the submission tool
were denied. The same read passed from `/tmp` after stopping and restarting both
the API and its dedicated database. This is actual Kestrel transport evidence,
separate from the official C# client's isolated API tests.

Reinstalling refused the existing profile without changing its credential,
configuration or release. A command-local unavailable Docker socket caused stop
to disable the API and report a nonzero partial database-shutdown failure; the
real Docker daemon remained running. Temporarily moving the token file did not
prevent stop, and the same private file was restored immediately. All 20
pre-existing containers retained their status, start timestamp and mounts.

The user unit was left active and enabled with both listeners bound to loopback.
Fresh PostgreSQL initialization required two automatic five-second service
retries before readiness; subsequent start succeeded. Actual reboot/login-cycle
acceptance, private-source enrollment and a live Codex model conversation remain
unproven. The initial profile contains no knowledge and runs no maintenance.

AgentOS received READY in Agent Mail 985 (thread 932). OrangeElk independently
reported consumer acceptance in Mail 987: two fresh Codex 0.172.0 processes in
different unrelated temporary directories, without per-launch credential
injection, each discovered only the reader, received the enrolled synthetic
scope's structured abstention, and were denied another scope without structured
context. A local HTTP-header helper reads the existing private token file on
demand. AgentOS owns that shared registration and separately verified its
dedicated profile excludes the companion servers. These are fresh-client protocol
checks, not model turns or private-project acceptance. Shared registration can be
removed independently with `codex mcp remove memory_workbench`; the service
rollback remains the stop command below.

Durable acceptance and continuation belong to Beads `mwb-ea7.12.9` and
`mwb-ea7.12.10`. Sanitized local receipts were retained under
`/tmp/mwb-workstation-acceptance/`; that temporary directory is not a backup.

## Fixed contract

| Setting | Value |
| --- | --- |
| API | `http://127.0.0.1:5117/mcp` |
| PostgreSQL binding | `127.0.0.1:5517` |
| Exact project | `memory-workbench-workstation-synthetic` |
| Source | `workstation-bootstrap-v1` |
| Caller | `codex-workstation` |
| User unit | `memory-workbench-workstation.service` |
| Container | `memory-workbench-workstation-postgres` |
| Named volume | `memory-workbench-workstation-postgres-data` |
| Profile directory | `~/.local/share/memory-workbench/workstation` |
| Credential file reference | `~/.local/share/memory-workbench/workstation/token` |

The endpoint accepts only the explicitly opted-in `get_project_context` MCP tool.
The same grant retains existing REST submission permissions. This profile points
Dapr at unavailable loopback port 1, so it cannot silently use shared Dapr state.
A REST submission can persist accepted work but cannot claim maintenance completion;
do not submit work through this read-only service profile. The read-only protocol
is useful with an empty exact-scope abstention. Positive synthetic context was
validated separately in the API protocol tests; installation creates no seed tool.

## Prerequisites and installation

The owning desktop user needs Docker access, an installed .NET SDK satisfying `global.json`,
a .NET 10 runtime, a user systemd manager, Git, OpenSSL and standard core utilities.
Docker must already be managed by the operator. No packages, system services,
login lingering, provider settings or shared Codex configuration are changed here.
Both fixed ports and all profile resource names must be unused. Installation resolves
the SDK and publishes from the repository directory even when invoked elsewhere.
`global.json` currently requests 10.0.401 with `rollForward=latestPatch`; an installed
compatible patch such as 10.0.404 is valid. The installer does not duplicate that
policy as an exact-version check or install/change SDKs or runtimes. It records the
actual resolved version in the private profile's non-secret `sdk-version` receipt,
the installation summary and status output.
Later start/status/stop operations require the installed runtime, not SDK tooling
or a `dotnet` command on the shell PATH.

Commit and validate the project-owned changes first. From this checkout:

```bash
./scripts/workstation-profile.sh install
```

An existing mise-managed environment can also invoke this command. A requested
`mise exec dotnet@10.0.401` environment may still resolve SDK 10.0.404 through the
shared host and `global.json`; the requested tool version is not proof of the SDK
actually used. On this workstation the repository SDK resolution was observed as
10.0.404 during the preflight repair. Earlier test commands that requested the mise
10.0.401 environment did not independently establish actual SDK 10.0.401 selection.

Installation refuses an existing profile, unit, container, volume, occupied port
or dirty checkout. It does not overwrite, rotate or delete existing state. It
publishes the API to `releases/<full-git-revision>` below the private profile,
creates a fresh PostgreSQL 18.3 container and named volume, generates a fresh
64-hex bearer credential and database password privately, and installs a user unit.
The container remains stopped and the unit is not enabled or started.

The private environment explicitly enables the existing bounded metrics exporter
at `http://127.0.0.1:4318/v1/metrics`. It does not create or manage the shared receiver.
An operator can deliberately disable or override `Metrics__Enabled` and
`Metrics__Endpoint` in that private environment file; those settings are not
hard-pinned in service arguments. Receiver outage does not decide request success.

The profile directory is private and its `config.env`, `postgres.env` and `token`
files are mode 0600. The required `EnvironmentFile` is not optional. The unit
hard-pins restricted mode and loopback URLs through command-line settings, so a
missing configuration file fails startup and an environment-mode change cannot
turn it into standalone mode. The published files and generated unit have an
integrity manifest; it is not authentication against another process under the
same user identity. No credential values are printed or passed in process arguments.

If installation fails after creating the profile, it reports failure and leaves
its partial resources for inspection. It does not delete a possibly populated
volume or pretend to have rolled back. Inspect exact resources before any manual
repair; rerunning install refuses the partial profile rather than replacing it.

## Start, status, restart and rollback

```bash
./scripts/workstation-profile.sh start
./scripts/workstation-profile.sh status
```

Start verifies the owned labels, image, loopback database binding, volume, private
files and installed file/unit hashes, then enables and starts only the named user
unit. Its pre-start steps start the dedicated container and check PostgreSQL
readiness. API execution starts only after PostgreSQL accepts connections. This
is process readiness, not proof of a valid authenticated context read.

Status prints revision and unit/container states, with no environment or log dump.
After the first successful start, API process failure restarts through the user
unit. A stopped or failed database is not complete application recovery; no accepted
Dapr queue/history recovery is established. The database remains separately owned.

For a controlled service restart, use stop followed by start:

```bash
./scripts/workstation-profile.sh stop
./scripts/workstation-profile.sh start
```

Stop verifies and disables/stops the owned API unit before checking Docker.
Stopping a known unit does not require its runtime credential files to exist. It
then verifies and stops the owned database container. If Docker is unavailable,
the command returns nonzero with an explicit partial-shutdown report: the API is
disabled/stopped, while database shutdown is unverified. Retry after Docker is
available; a mismatched database resource is never stopped.
It preserves the named volume, credentials, configuration, integrity manifest and
published release. Stop is also the rollback action. There is no automatic upgrade,
revision switch, uninstall, credential rotation or data deletion. Keep preserved
state until the operator explicitly selects a future repair or removal operation.

With login lingering disabled, an enabled user unit starts with the user's service
manager at login; it is not a pre-login boot guarantee. Do not change lingering
merely to make this profile available. An actual reboot or login cycle must be
reported separately from a stop/start test.

## Consumer registration and acceptance

Supply the private token file through the consumer's approved credential mechanism.
Only the file reference, endpoint and exact project/source above belong in handoffs.
Never print the token, paste it into chat, commit it, or place it in a URL or command
argument. See [ordinary Codex configuration](codex-companion.md) for a bearer
environment reference and per-invocation setup. Shared Codex configuration is
AgentOS-owned; this script does not edit it.

The installer does not run a model, call the MCP endpoint, or mutate source data.
Acceptance remains with the operator: record the installed revision and hashes,
verify initialize/list/call and exact-scope abstention, deny missing/wrong credentials
and other projects, then repeat after controlled service stop/start. Distinguish
those observations from an actual Codex model conversation, private-data adoption,
pre-login availability or host-loss/workflow recovery.

The unit follows the official [systemd service](https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html)
and [required environment file](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html#EnvironmentFile=)
contracts. Publishing uses a framework-dependent .NET release; the installed runtime
must continue to support it.
