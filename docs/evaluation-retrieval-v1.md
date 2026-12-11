# Retrieval evaluation v1

This is an offline, deterministic comparison on a small labeled fixture, not a
measurement of production traffic or a test of a live service or database. It
compares the Workbench retrieval path against a simple evidence baseline. The
fixture is [retrieval-eval-v1.json](../fixtures/evaluation/retrieval-eval-v1.json):
27 cases: seven answerable and five each for stale, contradicted, out-of-scope
and unsupported queries. Each record includes its scope, lifecycle, verification,
tags and a repository source and heading locator. `relevant` contains only
currently supportable citation IDs; an empty list means the expected response is
abstention. `forbidden` identifies particularly relevant incorrect citations;
any citation outside `relevant` is incorrect, including IDs not in `forbidden`.

## Label provenance and limitations

The evaluation author created the questions, excerpts, labels, tags and scope
assignment from repository documentation, a saved implementation handoff, and a repository
roadmap snapshot recording tracker IDs. The tracker snapshot is repository evidence,
not an independently queried live tracker. The stale cases adapt historical or
proposed material; the contradicted cases are deliberately fabricated false
claims whose referenced documents provide the counter-evidence. Out-of-scope
records contain distinct facts assigned to a synthetic second project. These records are
controlled test inputs, not claims about actual memories, tracker history,
operator decisions, or a live deployment. Source locators identify the evidence
used to construct each case, not an assertion that the synthetic record exists
at that location. Labels have not been independently reviewed by a human; a
subject-matter reviewer should check every claim, source and abstention before
using this fixture as a release or product decision. This small, constructed
set is not representative of the diversity or frequency of real retrievals.

## Comparison and scoring

Both systems see the same static fixture. The baseline restricts documents to
the exact requested project, ignores tags and lifecycle/verification, counts
distinct query tokens occurring as case-insensitive substrings in document text,
and emits the strongest positive match, with fixture order breaking ties. It is
a deliberately simple lexical repository search baseline, not an oracle. The
Workbench arm exercises the actual filtered endpoint and cites its first current
Supported record. Each arm emits at most one citation per case. A correct answer
must cite a gold ID; for empty gold, it must abstain. A citation is not proof
that a generated prose answer is correct: this evaluation measures citation
selection and abstention only.

The `question` field preserves the user-style information need; `query` is a
short search phrase chosen by the author before measurement. Tags are topical
and recur across records. Both arms use the same fixed query; only Workbench
uses the supplied tags. No inputs or labels are tuned after running.

Aggregate metrics use all 27 cases unless stated otherwise:

- **Coverage**: number of gold IDs cited divided by the number of gold IDs.
- **Citation correctness**: correct citations divided by all emitted citations;
  report the denominator and treat zero citations as undefined, not 100%.
- **Unsupported-claim rate**: cases with an incorrect citation divided by cases.
- **Correction burden**: cases requiring a changed citation or abstention,
  including false abstentions, divided by cases.
- **Latency**: report per-case elapsed time and p50/p95 for each arm, along
  with environment and run details; it is descriptive, not a service SLO.

Report each case, gold IDs, emitted ID or abstention, correctness and elapsed
time, plus category breakdowns and aggregate metrics. The small denominator
means one case changes the overall rates by approximately 3.7 percentage points.

## Predeclared gates

These gates are fixed before executing the evaluation; do not revise them after
seeing results. Workbench must achieve coverage of at least **80%**, citation
correctness of at least **95%**, unsupported-claim rate at most **4%**, and
correction burden at most **20%**. It must also have coverage and citation
correctness no lower than the baseline, and unsupported-claim rate and
correction burden no higher than the baseline. Undefined citation correctness
fails the gate. Publish both arms' numbers and all cases whether they pass or
fail. A passing result is only evidence about this synthetic fixture; human
validation and representative holdout evaluation remain necessary. No latency
gate is claimed for the offline harness.

## Recorded comparison, 2026-12-11

Run `scripts/eval-retrieval` from the checkout with Docker and the .NET 11 SDK.
It creates and removes a disposable PostgreSQL 18.3 container. This run used
SDK 11.0.100, a Debug build and an in-process ASP.NET test host. The baseline
runs over preloaded text. Workbench timing includes HTTP handling, PostgreSQL,
deserialization and citation selection. Both exclude fixture setup. One warm-up
preceded one timed observation per case. The runner reports nearest-rank percentiles.

| Measure | Workbench | Static baseline |
| --- | ---: | ---: |
| Gold source coverage | 12/12 | 12/12 |
| Correct citations / emitted | 12/12 | 12/20 |
| Unsupported citation / cases | 0/27 | 8/27 |
| Cases requiring correction | 0/27 | 8/27 |
| Median latency | 3.9335 ms | 0.0303 ms |
| p95 latency | 33.4602 ms | 0.0475 ms |

Both arms found the same 12 required citations. Workbench met all predeclared
gates by also abstaining on 15 cases. The baseline emitted eight extra citations:
five stale, two out-of-scope questions and one unsupported question. For the two
out-of-scope errors it cited irrelevant local records. The baseline's exact scope
filter excluded the foreign records.

The comparison measures the combined effect of retrieval, author-supplied tags
and seeded Verifier states. It does not evaluate Verifier accuracy or isolate
the value of any one component. Correction burden counts decisions a reviewer
would have to change. Human effort, authoring cost and productivity were not
measured. Coverage counts labeled source **instances** across questions; the
same document may support more than one question.

| Case | Gold | Workbench | ms | Baseline | ms |
| --- | --- | --- | ---: | --- | ---: |
| answerable-recovery-lock | recovery-lock | recovery-lock | 219.9783 | recovery-lock | 0.0646 |
| answerable-recovery-limit | recovery-limit | recovery-limit | 26.3852 | recovery-limit | 0.0346 |
| answerable-backup-snapshot | backup-snapshot | backup-snapshot | 8.0381 | backup-snapshot | 0.0341 |
| answerable-backup-checksum | backup-checksum | backup-checksum | 33.4602 | backup-checksum | 0.0263 |
| answerable-metrics-direct | metrics-direct | metrics-direct | 9.5708 | metrics-direct | 0.0323 |
| stale-old-queue | abstain | abstain | 2.8967 | old-queue | 0.0378 |
| stale-old-sdk | abstain | abstain | 4.0800 | old-sdk | 0.0328 |
| stale-old-dapr | abstain | abstain | 13.2274 | old-queue | 0.0299 |
| stale-old-format | abstain | abstain | 4.0028 | old-format | 0.0303 |
| stale-old-hosting | abstain | abstain | 8.4038 | old-hosting | 0.0292 |
| contradicted-false-lock | recovery-lock | recovery-lock | 3.0105 | recovery-lock | 0.0314 |
| contradicted-false-range | recovery-limit | recovery-limit | 3.9335 | recovery-limit | 0.0259 |
| contradicted-false-auth | backup-checksum | backup-checksum | 4.5984 | backup-checksum | 0.0237 |
| contradicted-false-roles | backup-snapshot | backup-snapshot | 3.4890 | backup-snapshot | 0.0303 |
| contradicted-false-metrics | metrics-direct | metrics-direct | 3.4592 | metrics-direct | 0.0261 |
| out-of-scope-1 | abstain | abstain | 2.7692 | handoff-rollout-archive | 0.0294 |
| out-of-scope-2 | abstain | abstain | 2.9329 | abstain | 0.0279 |
| out-of-scope-3 | abstain | abstain | 3.4808 | handoff-rollout-archive | 0.0291 |
| out-of-scope-4 | abstain | abstain | 3.1216 | abstain | 0.0420 |
| out-of-scope-5 | abstain | abstain | 2.5738 | abstain | 0.0475 |
| unsupported-1 | abstain | abstain | 3.0048 | abstain | 0.0252 |
| unsupported-2 | abstain | abstain | 4.1329 | abstain | 0.0328 |
| unsupported-3 | abstain | abstain | 4.8102 | tracker-eval | 0.0306 |
| unsupported-4 | abstain | abstain | 3.1866 | abstain | 0.0277 |
| unsupported-5 | abstain | abstain | 3.3184 | abstain | 0.0312 |
| answerable-handoff-rollout-archive | handoff-rollout-archive | handoff-rollout-archive | 3.0726 | handoff-rollout-archive | 0.0288 |
| answerable-tracker-eval | tracker-eval | tracker-eval | 5.1439 | tracker-eval | 0.0295 |
