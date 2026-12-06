"""Exercise the CLI against a private, synthetic SQLite history, not live model output."""
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / 'routing_audit.py'


class RoutingAuditTests(unittest.TestCase):
    def test_stage_boundaries_rounds_resume_and_unknowns(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / 'factory.db'
            db = sqlite3.connect(path)
            db.executescript('''
                CREATE TABLE runs(id, state, repo, bench_id, base_commit, commit_sha, metrics_recorded);
                INSERT INTO runs VALUES (1,'ReviewFailed','private',NULL,'a','b',1),(2,'Failed','private',NULL,NULL,NULL,0);
                CREATE TABLE tasks(run_id, number, plan, state, fix_round);
                INSERT INTO tasks VALUES (1,1,1,'Done',NULL),(1,2,1,'Done',1);
                CREATE TABLE executions(run_id, id, stage, role, task, attempt, state, cost_usd);
                INSERT INTO executions VALUES (1,1,'implement','implement',1,1,'Failed',NULL),
                    (1,2,'implement-repair','implement',1,1,'Succeeded',0), (1,3,'implement','implement',1,2,'Succeeded',1),
                    (1,4,'review-routing','factory',NULL,1,'Succeeded',NULL),(1,5,'review:ui#1','review',NULL,1,'Succeeded',1),
                    (1,6,'implement','implement',2,1,'Succeeded',0),(1,7,'review-routing','factory',NULL,1,'Failed',NULL),
                    (1,8,'review-routing','factory',NULL,1,'Succeeded',NULL),(1,9,'review:ui#2','review',NULL,1,'Limited',NULL),
                    (1,10,'review:ui#2','review',NULL,1,'Succeeded',0),(1,11,'replan','investigate',1,1,'Failed',NULL),
                    (1,12,'retry','factory',NULL,1,'Succeeded',NULL),(1,13,'retry','factory',NULL,1,'Failed',NULL),
                    (1,14,'review:acceptance#1','review',NULL,1,'Succeeded',NULL),(1,15,'review','review',1,1,'Succeeded',NULL);
                CREATE TABLE output_events(execution_id, seq, kind, text, at);
                INSERT INTO output_events VALUES (7,1,'review-routing','invalid draft',NULL),
                    (1,1,'system','verify private-check: private-command','2026-01-01T10:00:00Z'),
                    (1,2,'system','verify private-check: passed in 1:00','2026-01-01T10:01:00Z');
                CREATE TABLE reviews(run_id, id, round, reviewer, status, execution_id, task, attempt, approved);
                INSERT INTO reviews VALUES (1,1,1,'ui','Pass',5,NULL,1,1),(1,2,1,'acceptance','Fail',14,NULL,1,0),
                    (1,3,2,'ui','Pass',10,NULL,1,1),(1,4,NULL,NULL,NULL,15,1,1,0);
                CREATE TABLE review_decisions(run_id, id, round, action, selected);
                INSERT INTO review_decisions VALUES (1,1,1,'SendBack','["2:criterion:private-criterion"]');
                CREATE TABLE legacy_review_round_evidence(run_id, round, completed);
                INSERT INTO legacy_review_round_evidence VALUES (2,1,1),(2,2,0);
                CREATE TABLE interventions(run_id, kind, id);
                INSERT INTO interventions VALUES (1,'retry',1);
                CREATE TABLE replans(run_id, execution_id, failed_task, solvable);
            ''')
            for execution, number, decisions in [
                    (4, 1, [(name, True, 'Changed files unavailable or empty; selecting conservatively.') for name in ('ui', 'acceptance')]),
                    (8, 2, [('ui', True, 'Retained from round 1 despite no current path or specification match.'),
                            ('security', True, "Changed file 'private-file' matches non-documentation."),
                            ('ops', False, 'future private reason'), ('acceptance', True, 'Always selected by default.')])]:
                payload = dict(Round=number, Decisions=[dict(Name=n, Selected=s, Reason=r) for n, s, r in decisions])
                db.execute("INSERT INTO output_events VALUES (?,1,'review-routing',?,NULL)", (execution, json.dumps(payload)))
            db.commit()
            db.close()
            cmd = [sys.executable, SCRIPT, path, '--runs', '[2,3,1,1]']
            raw = subprocess.check_output(cmd, text=True)
            self.assertEqual(raw, subprocess.check_output(cmd, text=True))
            self.assertNotIn('private', raw)
            result = json.loads(raw)
            self.assertEqual([dict(id=3, reason='not found')], result['excluded'])
            run, legacy = result['runs']
            totals = result['observed_totals']
            self.assertEqual((2, 1, 1, 1, 1), tuple(totals[k] for k in ('ordinary_attempt_executions', 'fix_attempt_executions',
                                                                         'verify_repair_executions', 'fix_tasks', 'retry_executions')))
            self.assertEqual((2, 0, 1), (totals['retention_dispatches'], totals['retention_known_usd'], totals['retention_unpriced_dispatches']))
            self.assertEqual('ReviewFailed', run['state'])  # not excluded for being nonterminal
            stages = run['stages']
            self.assertEqual([(1, 'ordinary'), (2, 'ordinary'), (1, 'final-review-fix')],
                             [(e['attempt'], e['task_kind']) for e in stages['implement']])
            self.assertEqual([2], [e['execution'] for e in stages['implement-repair']])
            self.assertEqual(1, len(stages['replan']))
            self.assertEqual([], run['replan_decisions'])
            self.assertEqual([dict(execution_id=15, task=1, attempt=1, approved=0)], run['task_verdicts'])
            self.assertEqual([12], [e['execution'] for e in stages['retry']])
            self.assertIs(True, run['operator_retried'])
            self.assertEqual(1, run['observed_verification_minutes'])
            first, second = run['panel_rounds']
            self.assertEqual('path-fallback', first['decisions'][0]['reason'])
            self.assertEqual([2], first['sent_back_review_ids'])
            self.assertEqual(8, second['routing_execution'])
            self.assertEqual(['retained', 'path-match', 'unknown', 'default'], [d['reason'] for d in second['decisions']])
            self.assertEqual(1, second['decisions'][0]['from_round'])
            self.assertEqual([(9, None), (10, 0)], [(d['execution'], d['usd']) for d in second['dispatches']])
            self.assertEqual(['Pass'], [v['status'] for v in second['verdicts']])
            self.assertEqual(1, len(legacy['panel_rounds']))
            self.assertIsNone(legacy['panel_rounds'][0]['decisions'])
            self.assertIsNone(legacy['operator_retried'])
            self.assertIsNone(legacy['observed_verification_minutes'])
