# Memory Workbench

Memory Workbench is being developed as a local-first, evidence-governed memory
product for developers who resume agent-assisted work across sessions and tools.
The accepted first product hypothesis, release gates and evidence limits are in
[the product decision](docs/product-market-decision.md); the owner-approved scope
and execution authority are in [the CTO mandate](CTO-MANDATE.md).

## Current runnable slice

The implementation remains an experimental workbench for archiving a selected
source, reviewing evidence-linked knowledge candidates, and composing a scoped
successor handoff. It accepts declared-synthetic
`memory-workbench-synthetic-session-v1` JSON fixtures and explicitly uploaded
OpenAI Codex rollout JSONL exports. Choose only files you are authorized to
import. The app reads no other files and never scans local session histories.
Each upload is limited to 16 MiB. Codex `cwd` is retained as a source-reported
working directory; it does not verify project membership or source authenticity.
The adapter does not infer general meaning from arbitrary transcript records.
Reviewed findings can be retrieved for one exact reported project through
`GET /api/context?project=...` or the read-only Streamable HTTP MCP endpoint at
`/mcp` using the `get_project_context` tool. Retrieval never performs fuzzy or
cross-project matching and returns an explicit abstention when no accepted current
finding exists. Source requests and coordination records remain separate evidence
and grant no execution or permission authority.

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
or an explicitly selected Codex rollout export through the UI. Aspire runs
PostgreSQL, the API, and worker; Dapr Workflow owns the durable ingestion/review
wait; Marten stores immutable source bytes, source status, candidates, and review
history. Dapr's local Redis from `dapr init` stores workflow state. Wolverine is
optional and is not included in this slice.

The MCP endpoint uses the official C# SDK in stateless Streamable HTTP mode. It
currently exposes retrieval only: no import, review, correction, execution, or
permission-granting tool is available over MCP.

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
