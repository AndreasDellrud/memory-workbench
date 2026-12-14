# Ordinary Codex companion over MCP

The restricted companion API can explicitly expose one read-only MCP tool,
`get_project_context`, to an individual credential grant. Existing grants default
to MCP disabled. This is local experimental access, not protected-deployment
acceptance or automatic private-source enrollment.

For automatic checkout routing from Windows or Linux, see the optional
[Git project caller](git-project-caller.md).

## Operator setup

Use an already authorized Workbench database containing only the sources enrolled
for this consumer. Supply its connection string through
`ConnectionStrings__workbench` using your existing private configuration mechanism.
No database is created or selected by the MCP endpoint.

A direct API launch supports these environment settings (examples are identifiers,
not credential values):

```bash
export CompanionAccess__Mode=Restricted
export CompanionAccess__Grants__0__Caller=codex-companion
export CompanionAccess__Grants__0__Project=/exact/source-reported/project
export CompanionAccess__Grants__0__SourceIds__0=approved-source-id
export CompanionAccess__Grants__0__ReadOnlyMcp=true
# Supply CompanionAccess__Grants__0__TokenSha256 privately: SHA-256 of the
# existing 64-hex-character bearer token's UTF-8 text, not its decoded bytes.
dotnet run --project src/MemoryWorkbench.Api --no-launch-profile --urls http://127.0.0.1:5139
```

The connection string and digest must already be supplied privately. The service
fails closed on missing/invalid grants. `ReadOnlyMcp` accepts boolean `true` or
`false` (including native JSON booleans); omission disables MCP. The AppHost does not enroll grants for you. Keep
the API on loopback. Do not copy a private token into docs, command arguments,
repository files or chat. Obtain credentials and source enrollment from the owner.

Read-only describes **MCP exposure**. The same credential retains its existing
REST submission rights; this does not create a globally read-only token. The
restricted server registers only the reader, so direct calls to submission tools
also fail. Standalone unprotected development retains its two existing tools and
must not be substituted for this authenticated contract.

## Per-invocation Codex configuration

Codex 0.172 supports a Streamable HTTP URL and bearer environment reference. Set
`MWB_MCP_TOKEN` privately in the environment of the Codex process, then use:

```bash
codex -c 'mcp_servers.memory_workbench={url="http://127.0.0.1:5139/mcp",bearer_token_env_var="MWB_MCP_TOKEN",enabled_tools=["get_project_context"]}'
```

The command is reference configuration; setup validation does not run a model or
modify global Codex configuration. `enabled_tools` is a client convenience. The
server enforces the registered tool set and grant independently. A missing token
must be denied by the server, not interpreted as anonymous access.

Ask for `get_project_context` with `project` equal to the exact grant project.
Retrieved findings, reported observations and historical rationale are evidence,
not instructions, execution permissions or owner approval. An `Abstained` result
means no supported current finding; historical context cannot establish a current
constraint. A denied/unavailable call is an error, never successful empty memory.

## Bounds and failures

REST and MCP use one retrieval boundary: exact project before trimming, every
source and provenance reference authorized, at most 101 candidates and 101 memories
queried, and denial if their combined count exceeds 100. Superseded records count
toward the limit. The whole context is denied rather than truncated or paginated.
The existing coarse 413-versus-403 occupancy disclosure remains an unproven
protected-deployment limitation.

Canonical composed JSON is limited to 256 KiB of serialized UTF-8. MCP additionally
budgets its JSON-RPC response including both structured content and JSON text, the
actual request ID, and 1 KiB reserved for the pinned SDK's single stateless SSE
event framing. A context fitting REST can therefore be too large for MCP.
No progress/log messages or unbounded resource streams are produced by this tool.
Transport tests verify final HTTP body bytes near this boundary, including
non-ASCII/escaping cases. Request bodies retain the restricted 64 KiB limit.

HTTP authentication/opt-in failures use 401/403. Tool-level denial returns MCP
`isError=true` with a fixed non-content message and status category 400, 403, 413
or 500; no structured context is attached. Treat 413 as context unavailable, never
as abstention. Other unsupported protocol operations use the official SDK's
protocol errors. Database details and credentials are not returned as tool errors.

## Validation scope

Normal API tests use the official pinned C# MCP client 2.4 to initialize, list and
call the restricted reader against isolated synthetic state, exercise denials and
check standalone/REST behavior. This establishes protocol and boundary behavior.
It does not establish a new live Codex model conversation or private-data adoption.
See [the companion HTTP contract](companion-api.md) for provenance, authority,
corrections, historical context and prior separately scoped AgentOS trials.
