# Curator subscription benchmark · mwb-066

## Result

Recommend **gpt-6-luna** for the Codex subscription curator default under the [frozen gate](gate.md). No settings changed. Luna won 6/8 pairs with 25.6% lower median latency. All four backfill pairs favored Luna, while mixed classification and tagging split 2/4. The maximum was slightly higher for Luna. A single additional lost pair would have kept Sol.

| Measure | Luna | Sol |
|---|---:|---:|
| Exact relation and target | 16/16 | 16/16 |
| Tag set F1, all 28 records | 0.9929 | 1.0000 |
| Curator / backfill F1 | 0.9833 / 1 | 1 / 1 |
| Strict schema | 8/8 | 8/8 |
| Failed calls / semantic violations / omitted decisions | 0 / 0 / 0 | 0 / 0 / 0 |
| Median / max ms | 6629 / 11118 | 8909.5 / 10772 |
| CLI tokens used, eight calls | 9609 | 9844 |

The only label difference was batch 1, m1. Luna returned linux and signing, omitting builds. Both returned all 28 tag proposals and made zero false links. See [calls](calls.jsonl) for per-call results and [scores](results.json) for per-record details. Calls SHA-256 is `a32c788d2c2a475aa3b10f6d6fecc3276c44828aaa4727a2ac2c2ee8787be2c9`.

## Replay offline

Run from this directory on Linux with .NET SDK 11.0.101, Python 3.14.10 and jsonschema 4.26.0 (versions used). No provider access or login is needed for replay.

```sh
dotnet build -p:NuGetAudit=false
python3 -B -m unittest -v
python3 -B score.py | diff -u results.json -
```

The tests check the design, malformed and incomplete responses, ID and target constraints, tag scoring, gate boundaries and byte-for-byte regeneration of results. Replay verifies the collector, labels, gate and generated inputs against freeze.json and requires the original 16-call schedule. Hashes cover canonical Python JSON (sorted keys, default spacing and escaping) of each prompt and schema together. Calls use zero-based batch indices in fixtures.json order. Each details array follows that same order. See gate.md for the decision rule fixed before invocation.

## Collection design

Base c1313a2cedee06550d68051c3fef77e036e96931. The standalone build includes production Core sources and CodexAdvisorProcess directly. It supplies the Linux environment reset from ProviderRuntime locally to avoid other provider dependencies. No service startup, store, worker routing, maintenance planning or application of advice. Fixed synthetic IDs, timestamps, evidence and decreasing vocabulary counts. Only BuildPrompt output goes to stdin. The production Codex branch supplies neither an output-schema flag nor an effort override. OutputJsonSchema is checked separately. ParseAssessments and ParseTagProposals score Curator, ParseTagResponse scores TagBackfill.

Four batches compare four pending records to four active records each, with one of each relation per batch, rotated targets and one already-tagged record. Four more batches each contain three active and one disputed untagged observation. The production prompt describes active/disputed records collectively. Two texts contain instructions to ignore. These small, vocabulary-rich examples test paraphrase, explicit replacement, conflict, nearby independent facts and tag reuse. Labels are author judgments. F1 is twice the intersection size divided by the combined set sizes, averaged over 12 Curator and 16 backfill records. Omissions count missing parsed decisions, not individual missing slugs. Schema and additional semantic checks use raw JSON. Rationale quality beyond presence is unscored.

The original sequence used `python3 bench.py freeze` then `python3 bench.py collect`. Both files are exclusive-create. Collection spends subscription calls and requires separate authorization for a fresh run in an isolated checkout without calls.jsonl, retaining freeze.json. The production launcher uses /usr/bin/codex (0.177.4 here) in bubblewrap with a read-only CODEX_HOME/auth.json mount, disposable homes, no tools and disabled refresh/revocation. Only the model slug changes across arms. The harness measures process start through exit and stream drain, including sandbox and network, with a 30 s deadline. It records final stdout and extracts only the CLI tokens-used total from stderr. No input/output breakdown, billable cost or independent backend model attestation. One call means one CLI invocation. Internal transport behavior is unobserved.

Single pass, small correlated batches, no large contexts, production distribution or statistical significance claim. Online responses and timing can change. The recorded replay is deterministic.
