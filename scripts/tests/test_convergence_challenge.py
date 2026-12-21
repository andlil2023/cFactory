"""Fast checks for the challenge generator and grading boundary. Use --validate for real .NET runs."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import challenge_grade as grader
import convergence_challenge as challenge


class ChallengeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / 'block'
        self.data = challenge.prepare(self.root)

    def test_pins_distinct_starters_and_keeps_reference_code_out_of_each_tree(self):
        self.assertEqual(self.data, challenge.load(self.root))
        cases = self.data['cases']
        self.assertEqual(5, len({c['base'] for c in cases.values() if c['kind'] == 'deliver'}))
        self.assertEqual(2, sum(c['kind'] == 'clarify' for c in cases.values()))
        self.assertEqual({'green', 'red', 'CS0266', 'control'}, {c['starter'] for c in cases.values()})
        for name, case in challenge.CASES.items():
            tree = challenge.run(self.root/'repo', ['git', 'ls-tree', '-r', '--name-only', cases[name]['base']]).splitlines()
            self.assertEqual(set(tree), {'.gitignore', *challenge.PROJECTS, challenge.PROJECT_FILE,
                                         challenge.ENGINE, challenge.GATEWAY, 'RuleTests.cs', 'RegressionTests.cs'})
            variants = set(dict(case.variants()).values())
            self.assertEqual(2, len(variants))
            self.assertNotIn(case.reference, variants)
        with self.assertRaises(FileExistsError):
            challenge.prepare(self.root)

    def test_null_ids_are_excluded_in_reference_and_both_mutants(self):
        for name, file, guard in [('apportion', challenge.GATEWAY, 'x.Id is not null'),
                                  ('cursor', challenge.ENGINE, 'r.Id is not null')]:
            oracle = self.root/'bench'/name/'grade/files/oracle'
            for version in ('reference', 'mutant-1', 'mutant-2'):
                with self.subTest(case=name, version=version):
                    self.assertIn(guard, (oracle/version/file).read_text())
            self.assertIn('null,', (oracle/'Program.cs').read_text())
            self.assertIn('null,', challenge.CASES[name].tests)

    def test_mutation_tampering_invalidates_manifest(self):
        (self.root/'bench/calendar/grade/files/oracle/mutant-1/Engine/Rules.cs').write_text('drift')
        with self.assertRaisesRegex(ValueError, 'changed'):
            challenge.load(self.root)

    def test_protected_fixture_change_rejects_before_compiling(self):
        (self.root/'repo/RuleTests.cs').write_text('// disabled')
        with self.assertRaisesRegex(grader.Reject, 'protected file changed'):
            grader.grade(self.root/'repo', self.root/'bench/settlement/grade/files/oracle')

    def test_regression_requires_actual_failure_rows_not_just_nonzero_exit(self):
        oracle = self.root/'bench/settlement/grade/files/oracle'
        spec = json.loads((oracle/'spec.json').read_text())
        def grade(outcome, code):
            def run(work, *args):
                path = work/'results/checks.trx'
                path.parent.mkdir()
                path.write_text(f'<TestRun><Results><UnitTestResult testName="test" outcome="{outcome}"/></Results>'
                                '<ResultSummary outcome="Failed"/></TestRun>')
                return subprocess.CompletedProcess(args, code, '')
            with patch.object(grader, 'dotnet', run):
                return grader.regression(self.root/'repo', oracle, spec, 'mutant-1')
        with self.assertRaises(grader.Reject):
            grade('NotExecuted', 1)
        with self.assertRaises(RuntimeError):
            grade('Passed', 1)
        with self.assertRaises(RuntimeError):
            grade('Failed', 0)
        self.assertEqual(({'test'}, {'test'}), grade('Failed', 1))


if __name__ == '__main__':
    unittest.main()
