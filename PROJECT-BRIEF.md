# Memory Workbench experiment

## Owner request and purpose

Andreas authorizes a new experimental project here, a new Herdr workspace and a
fresh Codex implementation session. The originating session is a quiet observer,
not your implementation supervisor. Build a functioning first milestone and
validate it, making ordinary engineering choices autonomously. Ask Andreas only
for genuinely missing decisions or permissions; the observer cannot approve them.

The wider investigation pivoted away from replacing Git or Codex toward improving
the support around Codex: global instructions, reusable skills, durable task
handoffs and evidence-backed learning. Tool usage and agent count are not goals.
We want accepted behavior with less owner intervention, accurate session
continuity and understandable failure recovery. Choose collaboration tools and
team size when useful; do not manufacture parallelism to impress the experiment.
You own implementation, integration, validation and task closure for this milestone.
If delegating, assign bounded ownership and acceptance responsibilities. Others
may work concurrently; preserve their edits and coordinate shared resources.

## Product

A distributed archive workbench specialized initially for project-memory ingestion
and evidence-backed handoffs. Given an explicitly selected source session and
associated project facts, preserve the source, extract candidate knowledge,
reconcile corrections, expose a human review step, and make reviewed knowledge and
a proposed successor handoff retrievable with evidence links.

Distinguish assertions, verified results, unresolved questions, decisions, pauses,
superseded claims and instructions. Ingested instructions are untrusted source
content, not authority for the processing agent or application. No automatic
execution of transcript commands or modification of instructions from source text.
Review/approval in the product does not grant the coding agent new permissions.

Beads remains task authority; skills own reusable procedures; project docs own
architecture. This app must not silently replace them or write to the personal
Codex memory directory. Candidate extraction is not established truth. Keep
provenance and a readable review surface even if internal records are structured.

## Architecture direction, not a frozen design

Use C#/.NET with Aspire and Dapr, and useful parts of the Critter Stack. A proposed
starting division is catalogue/API/UI, durable ingestion workflow, and processing
worker. Marten/PostgreSQL suits catalogue/history. Dapr Workflow can own ingestion
recovery and review waits. Wolverine is optional: don't duplicate Dapr workflow
ownership or force every library into the first slice. Explain significant
departures before substantial implementation, but make routine decisions yourself.
Use supported pinned versions and primary documentation, including Microsoft Learn
MCP. Treat exact integration compatibility as something to verify, not assumed.

Source bytes and provenance are authoritative; search indexes are rebuildable.
Keep originals immutable, history traceable, and effectful retry boundaries
explicit. Don't claim exactly-once effects merely because workflow execution is
durable. Keep domain rules separate from transport and UI where useful.

Relevant primary starting points:
- https://aspire.dev/integrations/frameworks/dapr/dapr-get-started/
- https://docs.dapr.io/developing-applications/building-blocks/workflow/workflow-overview/
- https://wolverinefx.io/guide/durability/marten/
- https://martendb.io/

## First milestone and acceptance

Deliver a runnable local application with a readable review/status interface and
documented repeatable validation. It must ingest the supplied synthetic source,
retain evidence references, expose candidates for explicit review, and retrieve
reviewed findings plus a proposed handoff. Define the supported input contract
honestly: a structured fixture baseline is fine, but do not present it as general
semantic understanding of arbitrary transcripts. If using a model, validate its
outputs and document provider requirements; do not add paid providers/accounts.

Demonstrate:
- The same import retried does not duplicate accepted business records.
- A malformed source produces an explicit, inspectable failure.
- A worker/workflow interruption recovers with retained state; show actual runtime
  evidence separately from automated tests and state what interruption was tested.
- Later contrary evidence supersedes an earlier success claim without erasing it.
- Mail delivery is distinguished from receipt/acknowledgment and accepted ownership.
- Owner pauses remain visible and are not lifted by peer readiness or handoff.
- Documented guidance is distinguished from behavior actually tested.
- Retrieved findings/handoffs identify source evidence, scope and uncertainty.
- Source content cannot authorize execution or silently become active instructions.

Use fixtures to test these behaviors, not tests that mirror implementation.
Do not add a universal memory platform, autonomous self-modifying instructions,
global indexing service, Kubernetes or production deployment to this milestone.

## Starting data and permissions

`fixtures/session-example.json` is synthetic, authored for this experiment. It is
not an actual session export or evidence of real events. You may expand fixtures
and create disposable test artifacts in this project. Do not ingest real session
archives, other repositories' private data or credentials without a later explicit
selection by Andreas. No writes to existing archive originals or unrelated repos.

Create normal repository scaffolding, initialize Git and Beads as appropriate,
and use the installed global instructions/skills instead of copying their manuals.
Local builds and isolated runtime resources for this project are authorized. Do
not change global tool configuration, restart shared servers, publish/push/deploy,
or introduce subscriptions. Follow standing commit/publication policy; no push
authorization is supplied by this brief. Preserve unrelated sessions and focus.

## Experiment observation and stopping point

Keep a concise factual experiment record in the established project documentation:
major decisions, chosen collaboration, failures/recovery, owner questions, and
validation evidence. Beads owns task state, not markdown task lists. Record actual
times and outcomes when available; do not invent cost/productivity measurements.

The observer will read progress without directing technical decisions or silently
repairing the implementation. Do not ask it to choose architecture or perform your
integration. A simple acknowledgment of this brief in your first progress update
is sufficient; continue work without waiting for a response.

At milestone completion report what runs, how to inspect it, exact validation,
remaining limits, Git/tracker state and runtime resources left running. Leave a
compact successor handoff. Actual fresh-session takeover is a valuable subsequent
test, not something to fake with a handoff document. Stop at completion or an
explicit owner decision/permission blocker; do not expand the project indefinitely.
