"""Measure the pinned local worker on independent synthetic development data."""
import json
from pathlib import Path
import resource
import statistics
import struct
import subprocess
import sys
import time
import uuid

import numpy as np


root = Path(__file__).resolve().parents[1]
fixtures = [json.loads((root / "fixtures/evaluation" / name).read_text())
            for name in ("semantic-development.json", "semantic-development-validation.json")]
started = time.perf_counter()
process = subprocess.Popen(
    [sys.executable, "-IB", str(root / "src/MemoryWorkbench.Persistence/embedding_worker.py"), sys.argv[1]],
    env={"OPENBLAS_NUM_THREADS": "1", "TOKENIZERS_PARALLELISM": "false"},
    stdin=subprocess.PIPE, stdout=subprocess.PIPE,
)


def infer(texts, verify=False):
    request = uuid.uuid4().hex
    process.stdin.write(json.dumps({"requestId": request, "texts": texts, "verify": verify}).encode() + b"\n")
    process.stdin.flush()
    assert process.stdout.read(32) == request.encode()
    size, = struct.unpack("<I", process.stdout.read(4))
    assert size == (4 if verify else len(texts) * 384 * 4)
    rows = np.frombuffer(process.stdout.read(size), dtype="<f4")
    assert process.stdout.read(1) == b"\n"
    if verify:
        return rows.item()
    rows = rows.reshape(len(texts), 384)
    return rows / np.linalg.norm(rows, axis=1, keepdims=True)


try:
    assert process.stdout.read(1) == b"R"
    print(f"cold ready {(time.perf_counter() - started) * 1000:.1f} ms")
    times = []
    negatives = []
    hits = errors = 0
    for fixture in fixtures:
        summaries = fixture["summaries"]
        passages = infer(summaries)
        for case in fixture["queries"]:
            started = time.perf_counter()
            query = case["query"]
            scores = passages @ infer([query])[0]
            best = scores.argmax()
            similarity = scores[best]
            if case["gold"] is None:
                negatives.append(float(similarity))
            matched = similarity >= 0.70
            if 0.50 <= similarity < 0.70:
                matched = infer([query, summaries[best]], verify=True) >= 3.0
            times.append((time.perf_counter() - started) * 1000)
            if matched:
                if best == case["gold"]:
                    hits += 1
                else:
                    errors += 1
    print(f"development hits={hits} wrong={errors} maximum negative={max(negatives):.4f}")
    print(f"warm median={statistics.median(times):.1f} ms max={max(times):.1f} ms")
    started = time.perf_counter()
    infer(["Synthetic short text for the maximum batch."] * 33)
    print(f"33 short texts={(time.perf_counter() - started) * 1000:.1f} ms")
finally:
    process.stdin.close()
    process.wait(timeout=5)
usage = resource.getrusage(resource.RUSAGE_CHILDREN)
print(f"worker CPU {usage.ru_utime + usage.ru_stime:.3f}s peak RSS {usage.ru_maxrss} KiB (Linux)")
