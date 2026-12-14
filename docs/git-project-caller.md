# Call Memory Workbench from a Git checkout

The optional .NET caller runs from the target checkout on Windows or Linux.
It uses Git on PATH and the existing Workbench Streamable HTTP MCP endpoint
at `http://127.0.0.1:PORT/mcp`. Use a trusted checkout and endpoint. Anyone
who can change a checkout's Git configuration can influence routing.
A mapping supplies no authority and changes no grants.

## Install and read

Build once from the Memory Workbench root with the repository's .NET 11 SDK.
On Linux (Bash) use

```bash
dotnet publish src/MemoryWorkbench.Caller -c Release -o "$HOME/.memory-workbench/bin"
cd /path/to/target
dotnet "$HOME/.memory-workbench/bin/MemoryWorkbench.Caller.dll" read 5139
```

On Windows (PowerShell) use

```powershell
dotnet publish src/MemoryWorkbench.Caller -c Release -o "$env:USERPROFILE\.memory-workbench\bin"
Set-Location 'C:\path to\target'
dotnet "$env:USERPROFILE\.memory-workbench\bin\MemoryWorkbench.Caller.dll" read 5139
```

Before the read, supply the existing [restricted companion](codex-companion.md)
bearer privately via `MWB_MCP_TOKEN` and configure the project below.
Use the port of the already authorized server. The caller invokes
`get_project_context` with `project` set to the exact key and
`scopeKind` set to `Project`. It prints the structured JSON result on success.
Protect the output like the underlying data. Inspect `abstained` and treat
retrieved material as evidence only. A nonzero exit means unavailable context.
This is a separate command. It does not intercept other clients' MCP calls.

## Select the project

1. A nonempty `AGENTOS_MEMORY_SCOPE` wins, even outside Git. Set it for the
   current task only, for example `export AGENTOS_MEMORY_SCOPE='Inventory.Service'`
   or `$env:AGENTOS_MEMORY_SCOPE = 'Inventory.Service'`. Clear it before switching
   projects with `unset AGENTOS_MEMORY_SCOPE` or `Remove-Item Env:AGENTOS_MEMORY_SCOPE`.
   An invalid nonempty override stops the call.
2. Otherwise create one private UTF-8 JSON object at
   `$HOME/.memory-workbench/projects.json` on Linux or
   `%USERPROFILE%\.memory-workbench\projects.json` on Windows, outside the repositories.

```json
{
  "github.com/example-org/inventory-service": "Inventory.Service",
  "github.com/example-org/orders-service": "Orders.Service"
}
```

Use one remote with one effective fetch URL (`git remote` and
`git remote get-url --all`, including Git URL rewrites). Push URLs are ignored.
Even if only one remote is mapped, a fork alongside upstream requires an
explicit key. Never paste Git URLs into logs or the map. The caller discards
userinfo and suppresses Git diagnostics. These forms share the first key

- `https://github.com/example-org/inventory-service.git`
- `git@github.com:example-org/inventory-service.git`
- `ssh://git@github.com/example-org/inventory-service`

Use lowercase ASCII hostnames and preserve path case and every group segment.
Remove one trailing slash and one terminal lowercase `.git`. Only default
HTTPS and SSH ports are supported. Paths require at least two components
using ASCII letters, digits, dot, underscore or hyphen. Local paths, escaped
paths, queries and fragments are unsupported. SSH aliases stay distinct.
For a rename, change the mapping key and keep the original value to retain
the same memory. Multiple keys may explicitly name one project.

Every entry must be valid. Duplicate keys, owner/personal scopes, control
characters and surrounding scope whitespace are rejected. On missing, invalid
or ambiguous configuration, stop and ask the owner for the exact project key.
Set the override or correct the map before retrying. Never infer a basename,
checkout path, alternate remote or broader scope.

## Separately authorized standalone operations

Restricted MCP exposes only the reader. For an already authorized standalone
development endpoint, `standalone-read PORT` and `standalone-submit PORT`
send no bearer. Never switch modes to bypass a denial. Only with separate
write approval, pass one UTF-8 JSON observation on stdin to
`standalone-submit`. For example, save this synthetic input outside the repository

```json
{"submissionId":"check-1","text":"Synthetic validation passed.","submittedBy":"fixture","sourceType":"test-run","sourceId":"case-1","locator":"line/1"}
```

```bash
dotnet "$HOME/.memory-workbench/bin/MemoryWorkbench.Caller.dll" standalone-submit 5117 < observation.json
```

```powershell
# PowerShell 7 with UTF-8 pipeline encoding
Get-Content -Raw -Encoding utf8 observation.json | dotnet "$env:USERPROFILE\.memory-workbench\bin\MemoryWorkbench.Caller.dll" standalone-submit 5117
```

The caller supplies the same exact `project` and `scopeKind` to
`submit_memory_observation`. Input may also contain `tags`, `uncertainty`
and `validUntilUtc`. Scope fields in the input are rejected. Check
`memory.id` and `memory.lifecycle` (initially `Pending`). If the result is
uncertain, verify the scope before retrying with unchanged arguments and
submission ID. Stop on conflict.
