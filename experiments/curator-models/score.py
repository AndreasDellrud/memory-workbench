"""Offline replay of the frozen gate. Run from the benchmark directory."""
import json
from pathlib import Path
import re
from statistics import mean, median
import subprocess

from bench import BATCHES, MODELS, bridge, jsonschema, schedule, verify


def unique(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError('duplicate key')
    return obj


def inspect(raw, batch, schema):
    try:
        doc = json.loads(raw, object_pairs_hook=unique)
        jsonschema.Draft202012Validator(schema).validate(doc)
    except (ValueError, jsonschema.ValidationError):
        return False, []
    errors = []
    for field, key in [('assessments', 'pendingMemoryId'), ('tagProposals', 'memoryId')]:
        required = 'relation' if field == 'assessments' else 'Gold'
        allowed = {r['Id'] for r in batch['Rows'] if required in r}
        for item in doc[field]:
            mid = item[key]
            if mid not in allowed:
                errors.append(f'{field} duplicate/unexpected {mid}')
            allowed.discard(mid)
            if not item['rationale'].strip():
                errors.append(f'empty rationale {mid}')
            if field == 'assessments':
                target = item['targetMemoryId']
                if (target is not None if item['relation'] == 'Distinct'
                        else target not in batch['Active']):
                    errors.append(f'invalid target {mid}')
            else:
                tags = item['tags']
                if (not tags or len(set(tags)) != len(tags)
                        or any(not re.fullmatch('[a-z0-9][a-z0-9._-]{0,31}', t) for t in tags)):
                    errors.append(f'invalid tags {mid}')
    return True, errors


def score(call, schema):
    i = call['batch']
    batch = BATCHES[i]
    raw = '' if call['error'] else call['raw']
    valid, errors = inspect(raw, batch, schema)
    try:
        parsed = bridge('parse', i, raw=raw)
    except subprocess.CalledProcessError:
        errors.append('production parser failed')
        parsed = {'tags': {}, 'relations': {}}
    result = dict(schema=valid, violations=errors, missing=[], correct=0, false_links=0,
                  mistakes=[], f1={})
    for row in batch['Rows']:
        mid = row['Id']
        if 'Gold' in row:
            gold = set(row['Gold'])
            tags = set(parsed['tags'].get(mid, []))
            if not tags:
                result['missing'].append('tags ' + mid)
            result['f1'][mid] = 2 * len(gold & tags) / (len(gold) + len(tags))
        if 'relation' in row:
            predicted = parsed['relations'].get(mid)
            if not predicted:
                result['missing'].append('relation ' + mid)
            elif predicted == {k: row[k] for k in ('relation', 'target')}:
                result['correct'] += 1
            else:
                result['mistakes'].append(mid)
                result['false_links'] += predicted['relation'] != 'Distinct'
    return result


def summarize(calls, scores):
    times = [c['ms'] for c in calls]
    tokens = [c['tokens'] for c in calls if c['tokens'] is not None]
    return dict(
        failures=sum(c['error'] is not None for c in calls),
        schema_pass=sum(s['schema'] for s in scores),
        violations=sum(len(s['violations']) for s in scores),
        omissions=sum(len(s['missing']) for s in scores),
        correct=sum(s['correct'] for s in scores),
        false_links=sum(s['false_links'] for s in scores),
        f1={role: mean(x for s in group for x in s['f1'].values())
            for role, group in [('all', scores), ('curator', scores[:4]), ('backfill', scores[4:])]},
        median_ms=median(times), max_ms=max(times),
        tokens_reported=len(tokens), tokens=sum(tokens) if tokens else None)


def gate(luna, sol, wins):
    return {
        'complete': luna['schema_pass'] == 8 and
                    not any(luna[k] for k in ('failures', 'violations', 'omissions')),
        'classification': luna['correct'] >= max(15, sol['correct']) and not luna['false_links'],
        'tags': all(v >= max(.85, sol['f1'][k] - .03) for k, v in luna['f1'].items()),
        'speed': not (luna['failures'] or sol['failures']) and wins >= 6 and
                 luna['median_ms'] <= .85 * sol['median_ms']}


def replay():
    verify()
    calls = [json.loads(line) for line in Path('calls.jsonl').read_text().splitlines()]
    if [(c['batch'], c['model']) for c in calls] != list(schedule()):
        raise ValueError('Missing, extra or reordered calls')
    schema = bridge('prompt', 0)['schema']
    summary, details, times = {}, {}, []
    for model in MODELS:
        arm = [c for c in calls if c['model'] == model]
        scores = [score(c, schema) for c in arm]
        summary[model] = summarize(arm, scores)
        details[model] = scores
        times.append([c['ms'] for c in arm])
    wins = sum(a < b for a, b in zip(*times))
    passed = gate(*summary.values(), wins)
    return dict(summary=summary, luna_wins=wins, gate=passed,
                recommendation=MODELS[0 if all(passed.values()) else 1], details=details)


if __name__ == '__main__':
    print(json.dumps(replay(), indent=2))
