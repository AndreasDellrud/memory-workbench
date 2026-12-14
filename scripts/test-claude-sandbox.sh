#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
: "${MEMORY_WORKBENCH_TEST_DATABASE:?Select a disposable PostgreSQL test database}"
unset MWB_CLAUDE_CODE_OAUTH_TOKEN MWB_CLAUDE_API_KEY

results=$(mktemp -d)
trap 'rm -rf "$results"' EXIT
dotnet test tests/MemoryWorkbench.Api.Tests --no-restore --filter 'FullyQualifiedName~Claude' \
    --results-directory "$results" --logger 'trx;LogFileName=claude.trx'

# VSTest can return success when tests are skipped or the filter matches nothing.
python3 - "$results/claude.trx" <<'PY'
import sys
import xml.etree.ElementTree as ET

results = ET.parse(sys.argv[1]).findall(".//{*}UnitTestResult")
for result in results:
    if result.get("outcome") != "Passed":
        sys.exit(f"Required Claude test did not pass: {result.get('testName')}")
for name in ("IsolatedCuratorReadsStdinAndReturnsOnlyStructuredAdvice",
             "VerifierChecksStructuredCitation", "Claude_choices_are_role_local"):
    if not any(name in result.get("testName") for result in results):
        sys.exit(f"Missing required Claude test: {name}")
PY
