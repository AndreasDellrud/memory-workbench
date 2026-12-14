# mwb-066 decision rule frozen before collection

Eight pairs, four Curator then four TagBackfill. Luna starts odd pairs (one-based), Sol even. One CLI invocation per arm per prompt, serial, 30 seconds, no harness retries. Fail closed on incomplete collection. No tuning or exclusions.

Recommend switching the Codex subscription default from Sol to Luna only if Luna meets every condition.

* All eight calls succeed and produce strict production-schema JSON. No duplicate keys, duplicate or unexpected IDs, invalid target references, non-null Distinct targets, empty rationales, invalid or repeated slugs, or missing production-parsed decisions.
* At least 15/16 correct relation and target pairs, no fewer than Sol. Zero false non-Distinct links (including wrong relation or target).
* Mean per-record exact slug set F1 at least 0.85 and within 0.03 of Sol or better, both overall and on each role. Score normalized production proposals against Gold. Missing outputs score zero on both tasks. Existing tags exclude only the tag task.
* At least 15% lower median end-to-end CLI latency across the eight calls and faster on at least six pairs. Require successful timed calls on both sides for this comparison.

Otherwise retain Sol pending evidence. This conservative small screening test requires a material repeatable speed benefit for changing a working default. Token counts are descriptive only. Labels reward reuse of specific vocabulary, so even reasonable synonyms or extra tags cost precision.
