import json
from pathlib import Path
import unittest

from bench import BATCHES, MODELS, bridge, schedule
from score import gate, inspect, replay, score


class BenchmarkTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.schema = bridge('prompt', 0)['schema']

    def test_design(self):
        self.assertEqual(len(list(schedule())), 16)
        for i, batch in enumerate(BATCHES):
            prompt = bridge('prompt', i)['prompt']
            rows = batch['Rows']
            self.assertEqual(len({r['Id'] for r in rows}), 4)
            self.assertEqual(prompt.count('tagEligible=True |'), 3 if i < 4 else 4)
            self.assertNotIn('Gold', prompt)
            if i < 4:
                self.assertEqual({r['relation'] for r in rows},
                                 {'Distinct', 'SemanticDuplicate', 'Supersedes', 'Contradicts'})
            for row in rows:
                self.assertIn(row['Text'], prompt)
                self.assertTrue(set(row.get('Gold', [])) <= set(batch['Vocabulary'].split()))
                if row.get('target'):
                    self.assertIn(row['target'], batch['Active'])

    def test_invalid_and_failed(self):
        for raw in ['{}', 'bad', '{"assessments":[],"tagProposals":[],"assessments":[]}']:
            self.assertFalse(inspect(raw, BATCHES[0], self.schema)[0])
        for error in [None, 'timeout']:
            s = score(dict(batch=0, raw='', error=error), self.schema)
            self.assertEqual(len(s['missing']), 7)
            self.assertEqual(sum(s['f1'].values()), 0)
            self.assertFalse(s['schema'])

    def test_semantics(self):
        tag = dict(memoryId='m1', tags=['redis', 'cache', 'extra'], rationale='test')
        link = dict(pendingMemoryId='m1', relation='SemanticDuplicate',
                    targetMemoryId='a2', rationale='test')
        doc = dict(assessments=[link], tagProposals=[tag, tag, dict(tag, memoryId='m3')])
        s = score(dict(batch=0, raw=json.dumps(doc), error=None), self.schema)
        self.assertTrue(s['schema'])
        self.assertEqual(s['false_links'], 1)
        self.assertEqual(s['f1']['m1'], .8)
        self.assertEqual(len(s['violations']), 2)
        link.update(relation='Distinct')
        tag.update(tags=['BAD!'])
        self.assertCountEqual(inspect(json.dumps(doc), BATCHES[4], self.schema)[1], [
            "assessments duplicate/unexpected m1", "invalid target m1",
            "invalid tags m1", "tagProposals duplicate/unexpected m1", "invalid tags m1"])

    def test_thresholds(self):
        reference = dict(schema_pass=8, violations=0, omissions=0, failures=0, correct=15,
                         false_links=0, f1={'all': .88}, median_ms=1000)
        candidate = dict(reference, median_ms=850, f1={'all': .85})
        self.assertTrue(all(gate(candidate, reference, 6).values()))
        self.assertFalse(all(gate(candidate, reference, 5).values()))
        for key, value in dict(omissions=1, correct=14, false_links=1, schema_pass=7,
                               violations=1, failures=1, f1={'all': .84}, median_ms=851).items():
            self.assertFalse(all(gate({**candidate, key: value}, reference, 6).values()))

    def test_replay(self):
        result = replay()
        self.assertIn(result['recommendation'], MODELS)
        self.assertEqual(json.dumps(result, indent=2) + '\n', Path('results.json').read_text())
