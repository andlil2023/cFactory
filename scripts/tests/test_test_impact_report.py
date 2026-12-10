from contextlib import closing
import importlib.util
import json
from pathlib import Path
import unittest
import sqlite3
import tempfile

spec = importlib.util.spec_from_file_location('test_impact_report', Path(__file__).parents[1] / 'test_impact_report.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class TestImpactReportTests(unittest.TestCase):
    def evidence(self, task=1, attempt=1, selection=2, execution=3, retry=0):
        return {'task': task, 'attempt': attempt, 'selectionSeconds': selection, 'executionSeconds': execution,
                'gapRetrySeconds': retry, 'error': None, 'criteria': [], 'regressions': []}

    def test_retry_selection_and_execution_are_not_double_counted(self):
        events = [{'kind': 'test-impact-input', 'text': '{}'},
                  {'kind': 'test-impact-evidence', 'text': json.dumps(self.evidence())},
                  {'kind': 'test-impact-input', 'text': '{}'},
                  {'kind': 'test-impact-evidence', 'text': json.dumps(self.evidence(attempt=2, retry=7))}]
        result = module.summarize(events)
        self.assertEqual(4, result['selection_seconds'])
        self.assertEqual(6, result['targeted_execution_seconds'])
        self.assertEqual(7, result['selection_gap_retry_overhead_seconds'])
        self.assertEqual(17, result['total_seconds'])

    def test_confirmed_misses_deduplicate_across_repair_attempts(self):
        miss = {'candidate': 'abc', 'task': 1, 'test': {'project': 'p', 'method': 'Test.Method'}, 'reason': 'consumer'}
        event = {'kind': 'test-impact-confirmed-miss', 'text': json.dumps(miss)}
        result = module.summarize([event, event, {'kind': 'verify', 'text': 'Unexplained suite failure'}])
        self.assertEqual([miss], result['confirmed_misses'])

    def test_reference_map_events_report_tiers_skips_and_final_run_misses(self):
        evidence = {'task': 1, 'attempt': 1, 'selectionSeconds': 1, 'executionSeconds': 4, 'error': None, 'resultRows': 3,
                    'ran': {'direct': 2, 'oneHop': 1, 'unmappable': 0}, 'trimmed': {'direct': 0, 'oneHop': 0, 'unmappable': 5},
                    'unmappableListsRun': 0, 'skipped': 1}
        misses = {'selected': ['A.One'], 'trimmed': ['B.Two', 'B.Three'], 'unselected': ['C.Four']}
        events = [{'kind': 'test-impact-selection', 'text': '{}'},
                  {'kind': 'test-impact-evidence', 'text': json.dumps(evidence)},
                  {'kind': 'test-impact-misses', 'text': json.dumps(misses)}]
        result = module.summarize(events)
        self.assertTrue(result['cost_complete'])
        self.assertEqual(5, result['total_seconds'])
        self.assertEqual({'direct': 2, 'oneHop': 1, 'unmappable': 0}, result['ran_by_tier'])
        self.assertEqual({'direct': 0, 'oneHop': 0, 'unmappable': 5}, result['trimmed_by_tier'])
        self.assertEqual(1, result['skipped_tests'])
        self.assertEqual({'selected': 1, 'trimmed': 2, 'unselected': 1}, result['final_run_misses'])

    def test_selection_without_evidence_marks_total_unavailable(self):
        result = module.summarize([{'kind': 'test-impact-selection', 'text': '{}'}])
        self.assertFalse(result['cost_complete'])
        self.assertIsNone(result['total_seconds'])

    def test_interrupted_selection_marks_total_unavailable_not_zero(self):
        result = module.summarize([{'kind': 'test-impact-input', 'text': '{}'}])
        self.assertFalse(result['cost_complete'])
        self.assertIsNone(result['total_seconds'])

    def test_database_report_compares_only_matching_durable_suite_and_marks_missing_baseline(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'factory.db'
            with closing(sqlite3.connect(path)) as db, db:
                db.executescript('''CREATE TABLE runs(id INTEGER, repo TEXT, state TEXT);
                    CREATE TABLE executions(id INTEGER, run_id INTEGER, stage TEXT, state TEXT);
                    CREATE TABLE output_events(execution_id INTEGER, seq INTEGER, at TEXT, kind TEXT, text TEXT);
                    CREATE TABLE final_verification_enrollments(run_id INTEGER, commands_json TEXT);
                    INSERT INTO runs VALUES(1, 'cfactory', 'Succeeded'), (2, 'cfactory', 'Succeeded');
                    INSERT INTO executions VALUES(1, 1, 'implement', 'Succeeded'), (2, 2, 'implement', 'Succeeded');''')
                suite = json.dumps([dict(Name='tests', Command='dotnet', Args=['test'])])
                db.executemany('INSERT INTO final_verification_enrollments VALUES(?, ?)', [(1, suite), (2, suite)])
                db.executemany('INSERT INTO output_events VALUES(?, ?, ?, ?, ?)', [
                    (1, 1, '2026-01-01T00:00:00+00:00', 'system', 'verify tests: dotnet test CFactory.slnx'),
                    (1, 2, '2026-01-01T00:00:12+00:00', 'system', 'verify tests: passed in 0:12'),
                    (2, 1, '2026-01-02T00:00:00+00:00', 'test-impact-input', '{}'),
                    (2, 2, '2026-01-02T00:00:05+00:00', 'test-impact-evidence', json.dumps(self.evidence()))])
            result = module.report(path, 2)
            self.assertEqual('available', result['baseline']['status'])
            self.assertEqual(12, result['baseline']['historical_seconds_per_task'])
            self.assertEqual(5, result['baseline']['pilot_seconds_per_task'])
            with closing(sqlite3.connect(path)) as db, db:
                db.execute('DELETE FROM final_verification_enrollments WHERE run_id=1')
            self.assertEqual('unavailable', module.report(path, 2)['baseline']['status'])

    def test_historical_baseline_requires_complete_factory_boundaries(self):
        def event(at, text):
            return dict(at=at, text=text, execution_id=1, stage='implement', state='Succeeded', kind='system')
        start = event('2026-01-01T00:00:00+00:00', 'verify tests: dotnet test tests/Example.csproj')
        end = event('2026-01-01T00:00:12+00:00', 'verify tests: passed in 0:12')
        self.assertEqual((12, 1), module.historical_seconds([start, end], ['tests']))
        self.assertIsNone(module.historical_seconds([end], ['tests']))
        self.assertIsNone(module.historical_seconds([start], ['tests']))
        self.assertIsNone(module.historical_seconds([start, end], ['tests', 'other']))
        end['kind'] = 'assistant'
        self.assertIsNone(module.historical_seconds([start, end], ['tests']))


if __name__ == '__main__':
    unittest.main()
