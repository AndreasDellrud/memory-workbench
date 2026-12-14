import hashlib
import json
from pathlib import Path
import subprocess
import sys

import jsonschema

MODELS = ['gpt-6-luna', 'gpt-6.2-sol']
BATCHES = json.loads(Path('fixtures.json').read_text())


def bridge(command, index, *args, raw=''):
    return json.loads(subprocess.check_output(
        ['dotnet', 'bin/Debug/net11.0/Bench.dll', command, str(index), *args],
        input=raw, text=True))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def freeze():
    assert len(BATCHES) == 8
    return {
        'files': {name: digest(Path(name).read_bytes())
                  for name in ['gate.md', 'fixtures.json', 'Program.cs', 'Bench.csproj', 'bench.py']},
        'inputs': [digest(json.dumps(bridge('prompt', i), sort_keys=True).encode())
                   for i in range(len(BATCHES))]}


def schedule():
    for i in range(8):
        for model in MODELS[::1 if i % 2 == 0 else -1]:
            yield i, model


def verify():
    if freeze() != json.loads(Path('freeze.json').read_text()):
        raise ValueError('Frozen files or production prompt/schema mismatch')


if __name__ == '__main__':
    if sys.argv[1:] == ['freeze']:
        with open('freeze.json', 'x') as out:
            print(json.dumps(freeze(), indent=2), file=out)
    elif sys.argv[1:] == ['collect']:
        verify()
        with open('calls.jsonl', 'x') as out:
            for i, model in schedule():
                result = bridge('invoke', i, model)
                print(json.dumps(dict(batch=i, model=model, **result)), file=out, flush=True)
                print(i, model, result['ms'], result['error'], result['tokens'], flush=True)
    else:
        sys.exit('Use freeze or collect')
