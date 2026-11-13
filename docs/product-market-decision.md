# Initial product and market decision

Status: accepted for local MVP execution; public positioning and business model remain unapproved
Last researched: 2026-11-13

This is a source-grounded product hypothesis for the first market-facing slice,
not evidence of customer validation. It does not establish willingness to pay,
product/market fit, or a measurable productivity benefit. Beads issue
`mwb-ea7.2` owns the task and roadmap; this page records
the research and decision proposal.

## Recommendation

**Initial customer hypothesis:** an independent software developer who uses a
coding agent repeatedly across work sessions, and sometimes across agent
products, but currently has to reconstruct project decisions, evidence and
handoff state from prompts, chat history, repository documentation and task
trackers.

**Job to be done:** when resuming work or changing agents, recover the relevant
project facts and decisions with their sources, scope, review status and current
owner, so the developer can continue without treating an old assertion as
current truth or an ingested instruction as authority.

**Reversible first delivery model:** a single-user, local-first application on
the developer's workstation, with an explicit import/review surface and a
read-only retrieval/export interface. Start with one concrete coding-agent
source format and a documented portable output; add other import adapters only
after the core provenance and review flow is useful. Do not start with a hosted
multi-tenant service, team workspace, shared memory service or paid model
dependency. This follows the owner's local-first objective and the existing
prototype boundary; it is not proven to be what target customers will buy.

The first target is a **hypothesis**, not a market segment already established
by research. The narrower repeat-session developer is chosen because the owner
objective and current prototype both center on project continuity, source
provenance and coding-agent handoffs. No interviews or observed customer
behavior have been supplied.

## What the available evidence says

Stack Overflow's 2026 Developer Survey reports 30,903 valid responses across
169 countries. The survey was fielded June 23–August 5, 2026 and promoted
through Stack Overflow's own site, blog and opted-in email list. It is useful
first-party survey evidence about respondents, but its recruitment is
self-selected and does not estimate the addressable market or represent all
developers. [Methodology](https://survey.stackoverflow.co/2026/methodology)

Among 17,464 respondents to its work-AI question, 65.9% reported using AI coding
assistants or coding agents. In a separate question, 19.7% of 13,756 respondents
said they had delegated onboarding to a project/tool/codebase to an AI agent in
the prior 30 days; 26.4% reported delegating technical design or architecture
decisions. These figures establish that the adjacent work exists among
respondents; they do not show that people need, want or will pay for a separate
memory product. [AI tool usage](https://survey.stackoverflow.co/2026/ai/data),
[delegated tasks](https://survey.stackoverflow.co/2026/knowledge/data/know-agent-delegate)

In the 2026 survey, 79% of 13,945 respondents rated source attribution
important or very important when deciding whether to trust an AI technical
answer. Of 13,243 respondents to a separate control question, 64.1% said they
decide what information to give AI or choose from available sources/files/
systems. Separately, 10.4% said the AI chooses information automatically, 6.3%
were unsure what it uses, and 6.1% said someone else manages it. This supports
treating traceability and input control as product requirements. It does not
prove that a memory workbench will improve trust or output quality.
[Knowledge and source-attribution data](https://survey.stackoverflow.co/2026/knowledge/data)

The question about agent-memory/vector-database tools had 1,392 respondents:
Mem0 was the most-used listed product at 20%, followed by multiple alternatives
below 16%. That is evidence of an existing, fragmented tool category among this
subset, not an estimate of its size or a validation of this product's
differentiation. [AI agent storage tools](https://survey.stackoverflow.co/2026/ai/data)

## Alternatives and competitive position

| Alternative | Verified capabilities | Implication for this product |
| --- | --- | --- |
| Existing project files and task trackers | OpenAI documents `AGENTS.md` as project context Codex loads; Claude Code supports project instructions and `AGENTS.md`; GitHub documents repository custom instructions. Beads, Markdown and Git already provide visible, portable records. | Lowest-cost substitute and baseline. The workbench must make source selection, review, supersession and handoff retrieval materially easier than maintaining those files manually. It should link to, not replace, project docs and task tracking. |
| Built-in assistant memory | GitHub Copilot Memory spans several Copilot surfaces and stores repository facts/user preferences. GitHub says it checks citations against the current branch using model judgment, and says memory is not a guaranteed instruction mechanism. Claude Code provides instruction files and auto memory in its own environment. | Strong integration and convenience are hard to match. The proposed distinction is user-inspectable, source-linked, reviewable cross-session records that can be exported and consumed across tools. That portability advantage remains unbuilt and unvalidated. |
| General agent-memory services | Mem0 documents a self-hosted library/server with dashboard, user keys and audit log. Its documented default library uses OpenAI LLM/embeddings and local Qdrant/SQLite; the self-hosted server uses Postgres/pgvector and requires provider configuration. | Direct alternative, including self-hosting. Avoid competing on generic memory APIs, vector storage or framework breadth. Differentiate only if evidence-backed human review, lifecycle and project handoffs solve a distinct user problem. |
| Manual export/session archive | A developer can save transcripts, notes or handoffs in files, Git, a wiki or a task tracker. | High portability and control, but potentially more manual curation and retrieval. This is a serious baseline that an evaluation must include. |

Sources: [OpenAI Codex prompting guide](https://developers.openai.com/cookbook/examples/gpt-5/codex_prompting_guide),
[Claude Code memory](https://code.claude.com/docs/en/memory),
[GitHub Copilot Memory](https://docs.github.com/en/copilot/concepts/prompting-and-context/copilot-memory),
[GitHub custom instructions](https://docs.github.com/en/copilot/concepts/prompting-and-context/custom-instructions),
[Mem0 Open Source overview](https://github.com/mem0ai/mem0/blob/main/docs/open-source/overview.mdx),
[Mem0 self-hosted setup](https://github.com/mem0ai/mem0/blob/main/docs/open-source/setup.mdx).

The evidence does **not** establish that built-in memory is inadequate, that
cross-tool portability is a purchase driver, or that the workbench's review
surface is better than a disciplined repository wiki and task tracker. Those
are hypotheses to test. Competitor feature presence is not customer demand.

## Privacy and trust boundary

The initial product should have no hosted memory service, no account requirement,
no telemetry carrying source content, and no provider calls by default. Users
must explicitly choose the source files/sessions they import. Preserve the exact
source and provenance, expose what is retained, support export and deletion, and
make the destination and data sent to any later model/provider explicit before
that provider is enabled. Local storage does not itself provide encryption,
backup, access control or secure deletion; those properties must be documented
and tested before claiming them. Do not claim regulatory compliance.

The current owner brief prohibits importing real session archives without an
explicit source selection. The first product may use only synthetic/public
fixtures until that authorization exists. Retrieved source text remains data,
not executable instructions or permission. This aligns with both the product's
current authority boundary and survey respondents' reported emphasis on
controlling AI inputs; it is not a universal privacy preference claim.

Anthropic's current documentation distinguishes consumer and commercial
retention terms and says zero-retention arrangements apply only to eligible
products/accounts and require approval. Therefore, a later model-backed mode
must describe the actual provider, account class, controls and retention
conditions; “uses Claude” or “uses an API” alone is not a privacy guarantee.
[Anthropic retention FAQ](https://privacy.claude.com/en/articles/8956058-i-have-a-zero-data-retention-agreement-with-anthropic-what-products-does-it-apply-to)

## Proposed market-ready boundary

The first release should be considered ready for its chosen single-user
workstation use only when all of the following are demonstrated:

1. **Real, authorized input:** at least one documented, user-selected source
   format can be imported without altering its original bytes. Unsupported or
   malformed input fails visibly. No real archive is used for development or
   evaluation without explicit selection.
2. **Evidence-preserving review:** each durable candidate links to source
   location/hash and project scope, distinguishes assertion from verified fact,
   exposes uncertainty and review decision, and retains correction/supersession
   history. Every retrieved claim is traceable; unsupported retrieval abstains.
3. **Human control:** the user can inspect, accept, reject, correct, export and
   delete records; retrieved text cannot grant authority, silently become
   instructions, or trigger execution. Cross-project retrieval is opt-in and
   scope-checked.
4. **Durability and recovery:** normal restart, backup/restore and documented
   upgrade paths preserve exact source, review history and workflow/catalogue
   agreement. Automated tests and live recovery checks are reported separately.
5. **Repeatable local operation:** setup, health, supported versions, backup,
   restore and deletion steps are reproducible on the declared developer
   workstation platform. No network/provider dependency is hidden.
6. **Quality evidence:** a human-labeled evaluation set covers answerable,
   stale, contradicted, out-of-scope and unsupported questions. Report source
   coverage, unsupported-claim rate, stale/contradiction handling, reviewer
   corrections and latency. Compare with ordinary repo documentation/task
   tracking and saved handoffs. Do not claim better coding outcomes unless a
   predeclared task comparison demonstrates them without a material safety or
   correctness regression.

These are release gates to build toward, not claims about the current prototype.
The current implementation accepts only a synthetic structured fixture and has
not demonstrated general retrieval quality, real-input lifecycle behavior,
multi-user authorization, host-loss recovery or human visual acceptance. See
[the experiment record](experiment.md) for its bounded implementation evidence.

## Assumptions and owner decisions

| Item | Current recommendation | Evidence status / decision needed |
| --- | --- | --- |
| First customer | Independent software developer who resumes agent-assisted project work across sessions/tools. | Reversible hypothesis based on the owner's objective and adjacent survey evidence; no direct customer validation. Owner should confirm or choose a different initial customer before positioning/public launch. |
| First delivery | Single-user local-first workstation application, no hosted service/team collaboration in the first release. | Consistent with current project direction and source-data boundary; not tested for acceptable setup friction. |
| First agent source | Explicitly uploaded OpenAI Codex rollout JSONL, normalized into a portable record contract without scanning local session directories. | Accepted reversible engineering decision. The public Codex source defines and tests the rollout format; development uses synthetic/public fixtures until Andreas names one exact real export for acceptance. |
| Model processing | No implicit provider; keep import/review useful without a paid model and require explicit per-provider data-flow selection before model processing. | Owner decision required before adding any provider, account, subscription or external processing. |
| Team/enterprise | Defer shared multi-user records, administration, SSO, retention policy controls and compliance claims. | The current app has no authentication or multi-user authorization; revisit only after direct customer discovery and an agreed data/operational model. |
| Monetization | No price or free/paid decision yet. | No willingness-to-pay research or customer conversations; do not infer pricing from competitor plans. |

## Prioritized Beads roadmap proposal

The P0 review-notification crash-window repair is tracked separately in
`mwb-ea7.1`. It remains a prerequisite to the
workflow-agreement release gate below; this page and roadmap do not supersede
that work. The adjacent P1 failed-source inspectability gap is already tracked
in `mwb-ea7.3`; preserve that issue and do not
duplicate it.

| Priority | Roadmap outcome | Proposed Beads child |
| --- | --- | --- |
| P1 | Replace fixture-only intake with one explicitly authorized real-session export/import contract; preserve original bytes, scope, provenance and unsupported-format behavior. | `mwb-ea7.4` |
| P1 | Deliver reviewable, evidence-linked candidate correction/supersession and scoped retrieval/handoff for the first source; record abstention when provenance/scope is insufficient. | `mwb-ea7.5` |
| P1 | Make workstation installation and data operations reproducible, including backup/restore, deletion, provider/network disclosure and normal restart recovery for the chosen source. | `mwb-ea7.6` |
| P1 | Add a human-labeled retrieval/evidence evaluation against saved handoffs and existing docs/tracker; publish quality and failure results without claiming productivity gains. | `mwb-ea7.7` |
| P2 | Evaluate team/shared use, managed deployment, model/provider processing and paid packaging only after the single-user hypothesis has direct feedback and acceptable evidence. | `mwb-ea7.8` |

This order is provisional. Keep the existing Dapr Workflow and Marten/PostgreSQL
architecture unless a material problem is raised and agreed; the roadmap is a
product sequence, not authority to replace the owner-selected stack. Every
roadmap item needs an observable acceptance result and must be re-sequenced if
direct user evidence contradicts the hypothesis.

## Source and research limits

Research checked 2026-11-13. Vendor documentation can change and describes each
vendor's own product, not independent performance. The Stack Overflow survey is
first-party respondent data, but its convenience/self-selected recruitment and
question-specific respondent counts prevent treating the percentages as market
size, causal evidence, or proof of purchase intent. No customer interviews,
sales data, pricing tests, willingness-to-pay evidence or comparative product
evaluation were available for this decision.
