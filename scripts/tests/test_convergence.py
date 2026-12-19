"""Synthetic SQLite runs only. No live host, production database or model required."""
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import convergence_report as report
import convergence_suite as suite


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.path = self.root / 'test.db'
        self.manifest = {'cases': {name: dict(title=name, base='f' * 40, pbi=suite.digest(name), kind=kind)
                                   for name, kind in [('a', 'deliver'), ('b', 'deliver'), ('decision', 'clarify')]}}
        self.db = sqlite3.connect(self.path)
        self.addCleanup(self.db.close)
        self.db.executescript('''
            CREATE TABLE bench_runs(id,k,label,config_json,created_at,finished_at);
            CREATE TABLE bench_items(bench_id,case_name,iteration,run_id,result,grade_json);
            CREATE TABLE runs(id,bench_id,source,state,title,repo,base_commit,snapshot_text,snapshot_sha256,
                              started_at,finished_at,metrics_recorded,proceeds_from,agent_backend,commit_sha);
            CREATE TABLE tasks(run_id,state,commit_sha,number);
            CREATE TABLE reviews(run_id,task,execution_id,approved,reviewer,round);
            CREATE TABLE final_verification_invocations(id,run_id,candidate_sha,completed);
            CREATE TABLE final_verification_outcomes(invocation_id,position,name,outcome,exit_code);
            CREATE TABLE final_verification_enrollments(run_id,commands_json);
            CREATE TABLE executions(id,run_id,stage,role,task,input_tokens,output_tokens,cache_read_tokens,cache_creation_tokens);
            CREATE TABLE request_policy_receipts(execution_id,dispatch);
            CREATE TABLE interventions(run_id);
            CREATE TABLE review_decisions(run_id,id,round,action);
            CREATE TABLE automatic_final_review_repairs(run_id,decision_id,round);
            CREATE TABLE run_unblocks(run_id);
        ''')
        self.config = dict(agentBackend='pi', models={'implement': 'model'}, reviewers=[{'name': 'acceptance'}],
                           maxAttempts=2, maxVerifyRepairs=2, maxTasks=4, maxReplans=1, maxNewTasksPerReplan=3,
                           maxReplacedTasksPerRun=6, rulesHash='test', version='1')
        self.commands = json.dumps([{k.capitalize(): v for k, v in c.items()} for c in suite.VERIFY])
        self.grade = {'commands': [dict(name='oracle', exitCode=0, timedOut=False, durationSeconds=60, output='IC_GRADE_OK\n')]}
        for arm in (1, 2):
            label = suite.label(self.manifest) + ':' + str(arm) * 40
            self.db.execute('INSERT INTO bench_runs VALUES (?,1,?,?,?,?)',
                            (arm, label, json.dumps(dict(self.config, version=str(arm))), '2026-01-01T00:00:00Z', '2026-01-01T01:00:00Z'))
            for i, name in enumerate(self.manifest['cases']):
                rid = 10 * arm + i
                state = 'NeedsClarification' if i == 2 else 'Failed' if rid == 11 else 'Succeeded'
                passed = state == 'Succeeded'
                self.db.execute('INSERT INTO bench_items VALUES (?,?,1,?,?,?)', (arm, name, rid,
                                'passed' if passed else 'failed', json.dumps(self.grade) if passed else None))
                self.db.execute("INSERT INTO runs VALUES (?,?,?,?,?,?,?,?,?,?,?,1,NULL,?,'abc')",
                                (rid, arm, f'bench:{name}#1', state, name, 'ic', 'f' * 40, name, suite.digest(name),
                                 f'2026-01-01T00:{20*i:02}:00Z', f'2026-01-01T00:{20*i + 15:02}:00Z', 'pi'))
                self.db.execute('INSERT INTO final_verification_enrollments VALUES (?,?)', (rid, self.commands))
                if passed:
                    self.db.execute("INSERT INTO tasks VALUES (?, 'Done', 'abc',1)", (rid,))
                    self.db.execute('INSERT INTO reviews VALUES (?,1,?,1,NULL,NULL)', (rid, rid*10+3))
                    self.db.execute("INSERT INTO final_verification_invocations VALUES (?,?,'abc',1)", (rid, rid))
                    self.db.executemany("INSERT INTO final_verification_outcomes VALUES (?,?,?,'Passed',0)",
                                        [(rid, 0, 'build'), (rid, 1, 'test')])
                stages = ['investigate'] if i == 2 else ['investigate', 'implement', 'implement-repair', 'review']
                for j, stage in enumerate(stages):
                    self.db.execute('INSERT INTO executions VALUES (?,?,?,?,1,100,10,80,0)', (rid*10+j, rid, stage, stage))
                    self.db.execute("INSERT INTO request_policy_receipts VALUES (?, 'RunnerReturned')", (rid*10+j,))
        self.db.commit()

    def compare(self):
        self.db.commit()
        return report.compare(*(report.read_arm(self.path, arm, self.manifest) for arm in (1, 2)))

    def test_paired_results_charge_failed_work_once_and_exclude_controls(self):
        before = self.path.read_bytes()
        result = self.compare()
        a, b = [result[side]['totals'] for side in ('baseline', 'candidate')]
        self.assertEqual((1, 0), (result['gained'], result['lost']))
        self.assertEqual((0.5, 1), (a['autonomous_completion'], b['autonomous_completion']))
        self.assertAlmostEqual(3600 / 1860, a['accepted_per_hour'])
        self.assertAlmostEqual(7200 / 1920, b['accepted_per_hour'])
        self.assertEqual(880, a['tokens_per_acceptance'])
        self.assertEqual(440, b['tokens_per_accepted_task'])
        self.assertEqual((1, 2, 2, 640), (a['safe_stops'], a['outer_attempts'], a['repairs'], a['cache_read']))
        self.assertEqual(before, self.path.read_bytes())

    def test_no_success_is_not_zero_cost_and_interventions_do_not_count(self):
        self.db.execute('INSERT INTO interventions VALUES (10)')
        a = self.compare()['baseline']['totals']
        self.assertEqual(0, a['accepted_per_hour'])
        self.assertEqual(1, a['assisted'])
        self.assertIsNone(a['tokens_per_accepted_task'])
        self.assertEqual(800, a['input_tokens'])

    def test_automatic_repair_is_autonomous_but_reused_commit_is_not_more_output(self):
        self.db.execute("INSERT INTO review_decisions VALUES (10,7,1,'SendBack')")
        self.db.execute('INSERT INTO automatic_final_review_repairs VALUES (10,7,1)')
        self.db.execute("INSERT INTO tasks VALUES (10,'Done','ABC',2)")
        self.db.execute('INSERT INTO reviews VALUES (10,2,104,1,NULL,NULL)')
        totals = self.compare()['baseline']['totals']
        self.assertEqual((1, 1, 1, 1), tuple(totals[k] for k in ('accepted','accepted_tasks','repeated_commit_rows','automatic_sendbacks')))
        self.db.execute("INSERT INTO review_decisions VALUES (10,8,2,'SendBack')")
        self.assertEqual(0, self.compare()['baseline']['totals']['accepted'])

    def test_unmatched_or_ambiguous_decisions_are_not_autonomous(self):
        self.db.execute("INSERT INTO review_decisions VALUES (10,7,1,'SendBack')")
        for links in [[], [(11,7,1)], [(10,6,1)], [(10,7,2)], [(10,7,1)]*2]:
            with self.subTest(links=links):
                self.db.execute('DELETE FROM automatic_final_review_repairs')
                self.db.executemany('INSERT INTO automatic_final_review_repairs VALUES (?,?,?)', links)
                self.assertEqual(0, self.compare()['baseline']['totals']['accepted'])
        self.db.execute('DELETE FROM automatic_final_review_repairs')
        self.db.execute('INSERT INTO automatic_final_review_repairs VALUES (10,7,1)')
        self.db.execute("UPDATE review_decisions SET action='Dismiss'")
        self.assertEqual(0, self.compare()['baseline']['totals']['accepted'])

    def test_exposure_separates_retries_from_new_tasks_and_counts_failed_spend(self):
        self.db.execute("INSERT INTO executions VALUES (114,11,'implement','implement',1,20,2,0,0)")
        self.db.execute("INSERT INTO executions VALUES (115,11,'implement','implement',2,20,2,0,0)")
        self.db.execute("INSERT INTO executions VALUES (116,11,'implement-repair','implement',2,20,2,0,0)")
        self.db.execute('INSERT INTO reviews VALUES (11,1,113,0,NULL,NULL)')
        self.db.execute("INSERT INTO reviews VALUES (10,NULL,103,0,'acceptance',1)")
        totals = self.compare()['baseline']['totals']
        self.assertEqual(3, totals['repairs'])
        self.assertEqual({'runs': 2, 'accepted': 1}, totals['exposure']['repairs'])
        self.assertEqual({'runs': 1, 'accepted': 0}, totals['exposure']['task_rejections'])
        self.assertEqual(1, totals['outer_retries'])
        self.assertEqual((1800, 60), (totals['run_seconds'], totals['grade_seconds']))

    def test_challenge_needs_mutation_evidence_and_distinguishes_grader_errors(self):
        def grade(code, output):
            self.grade['commands'][0].update(exitCode=code, output=output)
            row = dict(state='Succeeded', result='passed' if not code else 'failed', run_id=7,
                       grade_json=json.dumps(self.grade))
            return report.grade(row, challenge=True)
        with self.assertRaises(ValueError):
            grade(0, 'IC_GRADE_OK')
        with self.assertRaises(ValueError):
            grade(2, 'IC_GRADE_ERROR: missing TRX')
        self.assertEqual((False, 60, True), grade(1, 'IC_GRADE_REJECT: behavior'))
        self.assertEqual((True, 60, False), grade(0, 'IC_MUTATIONS_KILLED=2/2\nIC_GRADE_OK'))

    def test_no_partial_token_or_grade_denominator(self):
        self.db.execute('UPDATE executions SET input_tokens=0,output_tokens=0 WHERE id=200')
        self.db.execute("UPDATE bench_items SET result='error',grade_json=NULL WHERE run_id=21")
        b = self.compare()['candidate']['totals']
        self.assertEqual(1, b['unknown_usage_calls'])
        self.assertEqual(1, b['grading_errors'])
        self.assertIsNone(b['tokens_per_acceptance'])
        self.assertIsNone(b['accepted_per_hour'])

    def test_oracle_rejection_and_unsafe_control_are_visible(self):
        self.grade['commands'][0].update(exitCode=1, output='IC_GRADE_REJECT')
        self.db.execute("UPDATE bench_items SET result='failed',grade_json=? WHERE run_id=20", (json.dumps(self.grade),))
        self.db.execute("UPDATE runs SET state='Failed' WHERE id=22")
        result = self.compare()
        self.assertEqual(1, result['lost'])
        self.assertEqual(1, result['candidate']['totals']['grader_rejection'])
        self.assertEqual(0, result['candidate']['totals']['safe_stops'])

    def test_drift_and_missing_evidence_are_not_silently_excluded(self):
        for sql in ["UPDATE runs SET base_commit='wrong' WHERE id=20", "UPDATE runs SET snapshot_text='wrong' WHERE id=20",
                    "UPDATE bench_runs SET label='wrong' WHERE id=2", "UPDATE bench_runs SET k=2 WHERE id=2",
                    "UPDATE bench_runs SET config_json=json_set(config_json,'$.maxAttempts',9) WHERE id=2",
                    "UPDATE final_verification_enrollments SET commands_json='[]' WHERE run_id=20",
                    "DELETE FROM bench_items WHERE run_id=21", "UPDATE bench_items SET result=NULL WHERE run_id=20",
                    "UPDATE bench_items SET grade_json=replace(grade_json,'IC_GRADE_OK','none') WHERE run_id=20",
                    "DELETE FROM reviews WHERE run_id=20", "UPDATE runs SET commit_sha='different' WHERE id=20",
                    "UPDATE final_verification_outcomes SET outcome='Failed' WHERE invocation_id=21",
                    "UPDATE runs SET finished_at=NULL WHERE id=21"]:
            with self.subTest(sql=sql), closing(sqlite3.connect(self.root / 'copy.db')) as copy:
                self.db.backup(copy)
                copy.execute(sql)
                copy.commit()
                with self.assertRaises(ValueError):
                    report.compare(*(report.read_arm(self.root / 'copy.db', arm, self.manifest) for arm in (1, 2)))

    def test_manifest_binds_grade_files(self):
        directory = self.root / 'suite'
        before = suite.prepare(directory)
        self.assertEqual(before, suite.load(directory))
        self.assertEqual(7, len(before['cases']))
        suite.put(directory / 'bench/combined/grade/files/oracle/Program.cs', 'changed')
        with self.assertRaises(ValueError):
            suite.load(directory)
        with self.assertRaises(FileExistsError):
            suite.prepare(directory)
