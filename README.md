# Memory Workbench

An experimental local workbench for archiving a selected synthetic session,
reviewing evidence-linked knowledge candidates, and composing a scoped successor
handoff. This first milestone accepts only the documented synthetic-session JSON
format. It does not infer general meaning from arbitrary transcripts.

## Run locally

Requirements: Docker, OpenSSL, `mise`, and the pinned .NET SDK 10.0.401. The
machine's system `dotnet` currently has no SDK, so use the repository script,
which selects the installed SDK and starts the pinned local Dapr CLI/runtime
when needed:

```bash
./scripts/run-local.sh
```

Open the Aspire dashboard URL printed by the AppHost. The API and review UI are
available at the `api` resource endpoint. Import `fixtures/session-example.json`
through the UI. Aspire runs PostgreSQL, the API, and worker; Dapr Workflow owns
the durable ingestion/review wait; Marten stores immutable source bytes, source
status, candidates, and review history. Dapr's local Redis from `dapr init` stores
workflow state. Wolverine is optional and is not included in this slice.

`./scripts/setup-local.sh` prepares local tool downloads. PostgreSQL catalogue
data uses the named `memory-workbench-postgres-data` volume and the AppHost's
project-scoped user secret, so ordinary AppHost stops preserve the catalogue.
Do not remove that volume to recover a workflow. Dapr system containers started
during validation are left running. Stop the AppHost with Ctrl+C when done.

## Validate

```bash
mise exec dotnet@10.0.401 -- dotnet test tests/MemoryWorkbench.Core.Tests/MemoryWorkbench.Core.Tests.csproj
```

See [docs/experiment.md](docs/experiment.md) for the stack compatibility record,
acceptance evidence, and limitations.
