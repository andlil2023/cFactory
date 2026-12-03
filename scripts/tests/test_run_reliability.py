"""Offline tests: python -m unittest discover -s scripts/tests -p 'test_*.py'."""
import copy
from contextlib import closing
import importlib.util
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("report", Path(__file__).parents[1] / "run_reliability.py")
report = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(report)


class ReliabilityTests(unittest.TestCase):
    def setUp(self):
        self.data = {t: [] for t in report.TABLES}

    def run_row(self, rid=1, **values):
        row = dict(id=rid, state="Failed", repo="r", finished_at="t", bench_id=None,
                   metrics_recorded=1, failure_reason="unrelated", proceeds_from=None, commit_sha="abc")
        row.update(values)
        self.data["runs"].append(row)
        return row

    def execution(self, rid=1, **values):
        row = dict(id=len(self.data["executions"]) + 1, run_id=rid, stage="implement", role="agent",
                   state="Failed", error="unknown", attempt=1, task=None, cost_usd=None)
        row.update(values)
        self.data["executions"].append(row)
        return row

    def event(self, x, text, kind="system", at="2026-01-01T00:00:00+00:00"):
        row = dict(execution_id=x["id"], seq=len(self.data["output_events"]) + 1, text=text, kind=kind, at=at)
        self.data["output_events"].append(row)
        return row

    def task(self, rid=1, number=1, **values):
        row = dict(run_id=rid, number=number, plan=1, title="Build", description="", state="Failed")
        row.update(values)
        self.data["tasks"].append(row)
        return row

    def feedback(self, rid=1, **values):
        body = values.pop("body", dict(reason="exit-code", summary="build failed with exit code 1."))
        row = dict(id=len(self.data["attempt_feedback"]) + 1, run_id=rid, step="implement", attempt=2,
                   task=None, created_at="2026-01-01T00:00:00Z", json=json.dumps(body))
        row.update(values)
        self.data["attempt_feedback"].append(row)
        return row

    def build(self, ids=None, observations=()):
        if ids is None:
            ids = [r["id"] for r in self.data["runs"]]
        return report.build_report(self.data, ids, observations)

    def figure(self, result, label):
        return next(f for f in result["figures"] if f["label"] == label)

    def test_selection_reproducibility_empty_and_no_mutation(self):
        self.run_row(1, state="Succeeded")
        self.run_row(2)
        self.run_row(3, state="Stopped")
        self.run_row(4, state="NeedsClarification")
        self.run_row(5, state="Running")
        self.run_row(6, repo=None)
        self.run_row(7, bench_id=1)
        self.run_row(8, finished_at=None)
        self.run_row(10)  # eligible, but deliberately not selected
        before = copy.deepcopy(self.data)
        first = self.build([99, 8, 7, 6, 5, 4, 3, 2, 1, 1])
        self.assertEqual(first, self.build([1, 2, 3, 4, 5, 6, 7, 8, 99]))
        self.assertEqual(before, self.data)
        self.assertEqual([1, 2, 3, 4], [r["id"] for r in first["runs"]])
        self.assertEqual(["included"] * 4 + ["unfinished state", "no repository", "benchmark", "missing finished_at", "not found"],
                         [r["disposition"] for r in first["selection"]])
        self.assertEqual(.5, self.figure(first, "failed")["value"])
        self.assertEqual(2, self.figure(first, "failed")["observed_denominator"])
        empty = self.build([])
        self.assertTrue(all(f["value"] is None and f["observed_denominator"] == 0 for f in empty["figures"]))
        self.assertIsNone(empty["failed_run_cost"]["known_usd"])
        self.assertIsNone(empty["verification"]["observed_minutes"])
        with self.assertRaises(ValueError):
            self.build([True])

    def test_retry_and_human_action_indicators(self):
        for rid in range(1, 14):
            self.run_row(rid, state="Succeeded", metrics_recorded=0 if rid in {5, 6, 7, 8} else 1)
        self.data["interventions"] += [dict(run_id=2, kind="retry"), dict(run_id=2, kind="retry"),
                                       dict(run_id=3, kind="accept"), dict(run_id=6, kind="accept"), dict(run_id=7, kind="retry")]
        self.execution(2, stage="retry", role="factory", state="Succeeded")
        self.execution(8, stage="retry", role="factory", state="Succeeded")
        self.execution(4, stage="retry", role="factory", state="Failed")  # unsuccessful request isn't retry
        self.data["review_decisions"] += [dict(id=1, run_id=9, action="Accept"), dict(id=2, run_id=10, action="SendBack"),
                                           dict(id=3, run_id=11, action="SendBack")]
        self.data["automatic_final_review_repairs"].append(dict(run_id=10, decision_id=2))
        self.data["run_unblocks"].append(dict(run_id=12))
        self.data["runs"][-1]["proceeds_from"] = 1
        results = {r["id"]: r for r in self.build()["runs"]}
        for rid in {2, 7, 8}:
            self.assertIs(results[rid]["completion_without_retry"], False)
            self.assertIs(results[rid]["completion_without_intervention"], False)
        for rid in {3, 9, 11, 12, 13}:
            self.assertIs(results[rid]["completion_without_retry"], True)
            self.assertIs(results[rid]["completion_without_intervention"], False)
        for rid in {4, 10}:
            self.assertIs(results[rid]["completion_without_intervention"], True)
        self.assertIsNone(results[5]["completion_without_retry"])
        self.assertIsNone(results[6]["completion_without_retry"])
        self.assertIs(results[6]["completion_without_intervention"], False)
        self.assertIs(results[1]["completion_without_intervention"], False)  # predecessor of proceed
        self.run_row(14, metrics_recorded=0)
        f = self.figure(self.build([14]), "completion without operator retry")
        self.assertEqual((1, 0, 0), (f["observed_denominator"], f["unknown_count"], f["numerator"]))

    def test_terminal_execution_and_recovered_incidents(self):
        self.run_row(1, failure_reason=f"Step 'implement' failed: {report.PI_ERROR}")
        self.feedback(1)
        x = self.execution(1, error=report.PI_ERROR)
        self.event(x, "OpenAI request failed: read ECONNRESET", "error")
        self.run_row(2, state="Succeeded")
        x = self.execution(2, error=report.PI_ERROR)
        self.event(x, "OpenAI request failed: read ECONNRESET", "error")
        x = self.execution(2, state="Succeeded")
        self.event(x, "OpenAI request failed, retry 1 of 3 in 2 s", "error")
        self.event(x, "OpenAI request failed: retry 2 of 3 in 4 s: read ECONNRESET", "error")
        self.run_row(3, failure_reason="factory restarted")
        self.run_row(4, failure_reason="Step 'implement' failed: verify 'ECONNRESET': could not start")
        x = self.execution(4, error="verify 'ECONNRESET': could not start")
        self.event(x, "verify ECONNRESET: command")
        self.run_row(5, failure_reason="unrelated")
        self.execution(5, error="read ECONNRESET")
        self.run_row(6, failure_reason=f"Step 'implement' failed: {report.PI_ERROR}")
        x = self.execution(6, error=report.PI_ERROR)
        self.event(x, "OpenAI request failed, retry 1 of 3 in 2 s: read ECONNRESET", "error")
        result = self.build()
        self.assertEqual(["provider interruption", None, "host restart", "command failure", "unknown", "unknown"],
                         [r["terminal_cause"] for r in result["runs"]])
        self.assertEqual(1, result["totals"]["feedback_events"])
        self.assertEqual(3, result["totals"]["pi_retry_output_events"])
        self.assertEqual(3, result["totals"]["failed_executions_by_kind"]["provider interruption"])
        self.assertEqual(1, self.figure(result, "succeeded")["numerator"])
        self.assertEqual(5, sum(f["numerator"] for f in result["figures"] if f["label"].startswith("terminal ")))
        self.assertEqual(5, self.figure(result, "terminal unknown")["observed_denominator"])

    def test_command_names_are_not_provider_diagnostics(self):
        for rid, body in [(1, dict(reason="exit-code", summary="ECONNRESET failed with exit code 1.")),
                          (2, dict(reason="timeout", summary="ECONNRESET did not finish within 10 minutes."))]:
            self.run_row(rid, failure_reason=f"Step 'implement' did not succeed after 2 attempts: {body['summary']}")
            self.feedback(rid, body=body)
            x = self.execution(rid, error=body["summary"], attempt=2)
            self.event(x, "verify ECONNRESET: command")
            text = "failed with exit code 1 after 0:05" if rid == 1 else "timed out after 10 min"
            self.event(x, "verify ECONNRESET: " + text)
        result = self.build()
        self.assertEqual(["command failure"] * 2, [r["terminal_cause"] for r in result["runs"]])
        self.assertEqual({"command failure": 2}, result["totals"]["failed_executions_by_kind"])
        # Also recognize results when feedback has been lost, without classifying the run by substring.
        self.data["attempt_feedback"].clear()
        self.assertEqual({"command failure": 2}, self.build()["totals"]["failed_executions_by_kind"])

    def test_restart_recovery_retains_evidence_not_a_second_outcome(self):
        self.run_row(state="Succeeded")
        self.execution(error="factory restarted")
        self.execution(stage="retry", role="factory", state="Succeeded")
        self.execution(state="Succeeded")
        self.task(description="old\n\nAn earlier try of this task ended: factory restarted.")
        result = self.build()
        self.assertIsNone(result["runs"][0]["terminal_cause"])
        self.assertEqual(1, result["totals"]["failed_executions_by_kind"]["host restart"])
        self.assertEqual(1, result["totals"]["runs_with_retained_restart_after_retry"])
        self.data["executions"].pop(0)  # host stopped between executions
        result = self.build()
        self.assertEqual(0, result["totals"]["failed_executions"])
        self.assertEqual(1, result["totals"]["runs_with_retained_restart_after_retry"])
        self.assertEqual(1, self.figure(result, "succeeded")["numerator"])
        self.assertEqual(0, self.figure(result, "failed")["numerator"])

    def test_numbered_rejections_do_not_use_a_different_tasks_title(self):
        for rid, kind in [(1, "exit-code"), (2, "review-rejected")]:
            r = self.run_row(rid)
            t = self.task(rid, title="Explain why it failed and improve diagnostics")
            self.task(rid, 2, title="Wrong task", state="Pending")
            summary = "build failed with exit code 1." if kind == "exit-code" else "Review found 1 blocking finding."
            self.feedback(rid, task=1, body=dict(reason=kind, summary=summary))
            r["failure_reason"] = f"Task 1 of 2 '{t['title']}' did not succeed after 2 attempts: {summary}"
        self.assertEqual(["command failure", "review exhaustion"], [r["terminal_cause"] for r in self.build()["runs"]])
        for r in self.data["runs"]:
            r["failure_reason"] = r["failure_reason"].replace("Task 1 of 2 'Explain why it failed and improve diagnostics'", "Task 2 of 2 'Wrong task'")
        result = self.build()
        self.assertEqual(["unknown"] * 2, [r["terminal_cause"] for r in result["runs"]])
        self.assertEqual(2, result["totals"]["feedback_events"])
        for r in self.data["runs"]:
            r["failure_reason"] = "Task 1 of 2 'Explain why it failed and improve diagnostics' failed and cannot be solved by a new plan: " + r["failure_reason"]
        self.assertEqual(["unknown"] * 2, [r["terminal_cause"] for r in self.build()["runs"]])

    def test_same_title_replans_and_unicode_truncation(self):
        for rid, kind in [(1, "exit-code"), (2, "review-rejected")]:
            r = self.run_row(rid)
            self.task(rid, 1, title="Same", plan=1)
            self.task(rid, 2, title="Same", plan=2)
            self.feedback(rid, task=1, body=dict(reason="exit-code", summary="old command rejection"))
            self.feedback(rid, task=2, body=dict(reason=kind, summary="terminal rejection"))
            x = self.execution(rid, task=2, stage="replan", state="Succeeded")
            reason = "😀" + "a" * 600
            self.data["replans"].append(dict(run_id=rid, plan=3, failed_task=2, execution_id=x["id"], solvable=0,
                                             reason=reason, created_at="2026-01-02T00:00:00Z"))
            r["failure_reason"] = "Task 1 of 1 'Same' failed and cannot be solved by a new plan: " + "😀" + "a" * 498
        result = self.build()
        self.assertEqual(["command failure", "review exhaustion"], [r["terminal_cause"] for r in result["runs"]])
        self.assertEqual(4, result["totals"]["feedback_events"])
        # The replan execution must corroborate its failed task number.
        self.data["executions"][1]["task"] = 1
        self.assertEqual("unknown", self.build()["runs"][1]["terminal_cause"])
        self.assertEqual("a" * 499 + "�", report.utf16_prefix("a" * 499 + "😀"))

    def test_legacy_and_final_rejections(self):
        r = self.run_row(failure_reason="Step 'implement' stopped after attempt 2: rejected")
        self.feedback(body=dict(reason="review-rejected", summary="rejected"))
        self.assertEqual("review exhaustion", self.build()["runs"][0]["terminal_cause"])
        self.task()
        self.data["attempt_feedback"][0]["task"] = 1
        self.assertEqual("review exhaustion", self.build()["runs"][0]["terminal_cause"])
        self.data["attempt_feedback"][0]["task"] = None
        self.data["tasks"].clear()
        r["failure_reason"] = "Task 1 of 1 'Build' did not succeed after 2 attempts: rejected"
        self.task()
        self.assertEqual("review exhaustion", self.build()["runs"][0]["terminal_cause"])
        self.task(number=2, plan=2)
        self.assertEqual("unknown", self.build()["runs"][0]["terminal_cause"])

    def test_blockers_are_matched_within_task_and_prior_review_only(self):
        self.run_row()
        def add(task, findings, **values):
            row = dict(id=len(self.data["reviews"]) + 1, run_id=1, task=task, round=None, reviewer=None,
                       created_at="2026-01-01", findings=json.dumps(findings))
            row.update(values)
            self.data["reviews"].append(row)
        must = dict(severity="must", file="a.cs", rule="R1", criterion="AC1")
        add(1, [must, dict(must, severity="should")])
        add(1, [dict(must, rule="r1"), dict(severity="must", file="b.cs"), dict(must, file="b.cs", rule=None)])
        add(1, [dict(must, file="b.cs", rule=None, criterion="ac1")])
        add(2, [must])
        add(None, [must], round=1, reviewer="panel")
        add(1, [must], round=1, reviewer="panel")
        result = self.build()["runs"][0]["task_blockers"]
        self.assertEqual(dict(task=1, observed_blocker_findings=4, repeated_blocker_findings=2, unmatchable_observations=1,
                              reviews_observed=3, repeat_indicator=True), result[0])
        self.assertEqual(0, result[1]["repeated_blocker_findings"])
        self.task(number=3)
        f = self.figure(self.build(), "task with repeated blocking findings")
        self.assertEqual((3, 2, 1, 1), tuple(f[k] for k in ("eligible_population", "observed_denominator", "unknown_count", "numerator")))

    def test_verification_intervals_include_repairs_and_preserve_missing_tails(self):
        self.run_row()
        x = self.execution()
        self.event(x, "verify build: dotnet build")
        self.event(x, "verify build: failed with exit code 1 after 1:00", at="2026-01-01T00:01:00+00:00")
        self.event(x, "verify build: dotnet build", at="2026-01-01T00:02:00+00:00")
        self.event(x, "verify build: 50 more lines not shown", at="2026-01-01T00:02:30+00:00")
        self.event(x, "verify build: passed in 1:00", at="2026-01-01T00:03:00+00:00")
        result = self.build()
        self.assertEqual(2, result["verification"]["observed_minutes"])
        self.assertEqual(1, result["verification"]["complete_runs"])
        self.assertEqual(2, len(result["runs"][0]["verification"]["intervals"]))
        self.event(x, "verify test: dotnet test", at="2026-01-01T00:04:00+00:00")
        result = self.build()
        self.assertEqual(2, result["verification"]["observed_minutes"])
        self.assertEqual(1, result["verification"]["incomplete_starts"])
        self.assertEqual(1, result["verification"]["unknown_or_incomplete_runs"])
        self.event(x, "verify test: passed in 1:00", at="invalid timestamp")
        self.assertEqual(1, self.build()["verification"]["unpaired_results"])
        self.run_row(2, state="Succeeded")  # missing all command output is unknown, not zero
        self.assertEqual(2, self.build()["verification"]["unknown_or_incomplete_runs"])

    def test_failed_run_verification_excludes_recovered_and_stopped_cost(self):
        for rid, state in [(1, "Failed"), (2, "Succeeded"), (3, "Stopped"), (4, "Failed")]:
            self.run_row(rid, state=state)
            x = self.execution(rid, state="Succeeded", cost_usd=1)
            self.event(x, "verify test: dotnet test")
            if rid != 4:  # interrupted command: no estimated tail
                self.event(x, "verify test: passed in 1:00", at="2026-01-01T00:01:00+00:00")
        result = self.build()
        self.assertEqual(3, result["verification"]["observed_minutes"])
        self.assertEqual(dict(unit="minutes", eligible_population=2, complete_runs=1,
                              unknown_or_incomplete_runs=1, observed_minutes=1,
                              incomplete_starts=1, unpaired_results=0), result["failed_run_verification"])
        empty = self.build([2])["failed_run_verification"]
        self.assertEqual(0, empty["eligible_population"])
        self.assertIsNone(empty["observed_minutes"])
        self.assertEqual(2, result["failed_run_cost"]["known_usd"])

    def test_failed_run_cost_preserves_partial_unknown_zero_and_recovery(self):
        for rid in range(1, 5):
            self.run_row(rid, state="Succeeded" if rid == 4 else "Failed")
        self.execution(1, cost_usd=1.25)
        self.execution(1, cost_usd=.75)
        self.execution(1, role="factory", cost_usd=90)
        self.execution(2, cost_usd=0)
        self.execution(3, cost_usd=.5)
        self.execution(3, cost_usd=None)
        self.execution(4, cost_usd=100)
        result = self.build()["failed_run_cost"]
        self.assertEqual(dict(unit="USD", eligible_population=3, complete_runs=2, unknown_or_incomplete_runs=1,
                              known_usd=2.5, complete_run_usd=2), result)
        self.assertIsNone(self.build([4])["failed_run_cost"]["known_usd"])
        self.assertEqual(0, self.build([2])["failed_run_cost"]["known_usd"])
        self.data["executions"] = []
        self.assertIsNone(self.build([1])["failed_run_cost"]["known_usd"])
        self.assertEqual(1, self.build([1])["failed_run_cost"]["unknown_or_incomplete_runs"])

    def observation(self, rid, kind, **values):
        row = dict(run_id=rid, kind=kind, comparable=True, baseline_scope="narrow" if kind == "full-suite" else "local",
                   target_scope="full" if kind == "full-suite" else "ci", baseline_revision="abc", target_revision="abc",
                   baseline_result="passed", target_result="failed", baseline_evidence="log A", target_evidence="log B")
        row.update(values)
        return row

    def test_regressions_need_paired_same_revision_comparable_evidence(self):
        for rid in range(1, 7):
            self.run_row(rid, state="Succeeded")
        for kind in ("full-suite", "ci"):
            observations = [self.observation(1, kind), self.observation(2, kind, target_result="passed"),
                            self.observation(3, kind, baseline_result="failed"),
                            self.observation(4, kind, target_revision="other"),
                            self.observation(5, kind, comparable=False)]
            result = self.build(observations=observations)
            f = self.figure(result, kind + "-only regression")
            self.assertEqual((6, 3, 3, 1, 1 / 3), tuple(f[k] for k in ("eligible_population", "observed_denominator", "unknown_count", "numerator", "value")))
            self.assertIsNone(result["runs"][5]["comparisons"][0 if kind == "full-suite" else 1]["regression"])
            with self.assertRaises(ValueError):
                self.build(observations=observations + observations[:1])

    def test_real_sqlite_readonly_snapshot_and_cli(self):
        self.run_row(state="Succeeded")
        # SQLite integration uses real tables/column names consumed by the report. An input
        # schema missing a required table fails visibly rather than fabricating empty history.
        with tempfile.TemporaryDirectory() as folder:
            source = Path(folder) / "factory.db"
            snap = Path(folder) / "snapshot.db"
            with closing(sqlite3.connect(source)) as db:
                db.execute("PRAGMA journal_mode=WAL")
                for name, rows in self.data.items():
                    if rows:
                        columns = list(rows[0])
                        db.execute(f'CREATE TABLE {name} ({",".join(columns)})')
                        db.executemany(f'INSERT INTO {name} VALUES ({",".join("?" for _ in columns)})',
                                       [tuple(r[c] for c in columns) for r in rows])
                    else:
                        db.execute(f'CREATE TABLE {name} (unused)')
                db.commit()
                report.snapshot(source, snap)
            before = snap.read_bytes()
            loaded = report.load(snap)
            self.assertEqual(self.build(), report.build_report(loaded, [1]))
            command = [sys.executable, str(SPEC.origin), str(snap), "--runs", "[1]"]
            first = subprocess.run(command, capture_output=True, check=True).stdout
            self.assertEqual(first, subprocess.run(command, capture_output=True, check=True).stdout)
            self.assertEqual(self.build(), json.loads(first))
            self.assertEqual(before, snap.read_bytes())
            with self.assertRaises(ValueError):
                report.snapshot(source, snap)
            missing = subprocess.run([sys.executable, str(SPEC.origin), str(source.parent / "missing.db"), "--runs", "[]"], capture_output=True)
            self.assertNotEqual(0, missing.returncode)
            self.assertFalse((source.parent / "missing.db").exists())


if __name__ == "__main__":
    unittest.main()
