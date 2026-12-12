"""Offline inference worker. Local framed requests return embeddings or a single verifier logit."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import struct
import sys

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer


def asset(directory, name, size, digest):
    with (directory / name).open("rb") as stream:
        data = stream.read(size + 1)
    if len(data) != size or hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("Unexpected local model asset")
    return data


def main():
    ort.disable_telemetry_events()
    directory = Path(sys.argv[1])
    tokenizer = Tokenizer.from_str(asset(directory, "tokenizer.json", 711396,
        "d241a60d5e8f04cc1b2b3e9ef7a4921b27bf526d9f6050ab90f9267a1f9e5c66").decode())
    tokenizer.no_padding()
    tokenizer.no_truncation()
    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    model = ort.InferenceSession(asset(directory, "model.onnx", 34014426,
        "6c9c6101a956d62dfb5e7190c538226c0c5bb9cb27b651234b6df063ee7dbfe4"),
        options, providers=["CPUExecutionProvider"])
    verifier_tokens = Tokenizer.from_str(asset(directory, "verifier-tokenizer.json", 3558643,
        "727009a8214ddfa5af1deedf1006d4d06e8e51e54aa5f03566263d4e19bfcdce").decode())
    verifier_tokens.no_padding()
    verifier_tokens.no_truncation()
    verifier = ort.InferenceSession(asset(directory, "verifier.onnx", 82821509,
        "7037afc2d93bfabb15637a98f0a183eab8c3064dfd2b62d286d6f38a149cefe1"),
        options, providers=["CPUExecutionProvider"])
    def embed(text):
        tokens = tokenizer.encode(text)
        if len(tokens.ids) > 256:
            return np.zeros(384, dtype="<f4")
        inputs = {"input_ids": [tokens.ids], "attention_mask": [tokens.attention_mask],
                  "token_type_ids": [tokens.type_ids]}
        hidden = model.run(None, {k: np.asarray(v, dtype=np.int64) for k, v in inputs.items()})[0]
        return hidden[0, 0].copy()

    def verify(query, summary):
        pair = verifier_tokens.encode(query, summary)
        if len(pair.ids) > 256:
            return -100.0
        inputs = {"input_ids": [pair.ids], "attention_mask": [pair.attention_mask]}
        return verifier.run(None, {k: np.asarray(v, dtype=np.int64) for k, v in inputs.items()})[0].item()

    # Each invocation uses the original single-text quantization and pooling.
    # Limit parallelism across texts, including for a full cold snapshot.
    with ThreadPoolExecutor(max_workers=2) as pool:
        list(pool.map(embed, ("Local encoder startup.", "Checking the local model.")))
        verify("Is the model ready?", "The local model is starting.")
        sys.stdout.buffer.write(b"R")
        sys.stdout.buffer.flush()
        for line in sys.stdin.buffer:
            request = json.loads(line)
            texts = request["texts"]
            if request.get("verify", False):
                rows = [verify(*texts)]
            elif len(texts) == 1:
                rows = [embed(texts[0])]
            else:
                rows = list(pool.map(embed, texts))
            payload = np.asarray(rows, dtype="<f4").tobytes()
            sys.stdout.buffer.write(request["requestId"].encode("ascii") + struct.pack("<I", len(payload)))
            sys.stdout.buffer.write(payload + b"\n")
            sys.stdout.buffer.flush()
            del line, request, texts


if __name__ == "__main__":
    main()
