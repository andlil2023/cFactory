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

    def first_repair_history(self):
        self.run_row()
        self.task()
        reviews = []
        must = dict(severity="must", problem="Blocking finding")
        for attempt in (1, 2):
            outer = self.execution(task=1, attempt=attempt, error="Review found 1 blocking finding.")
            child = self.execution(task=1, attempt=attempt, stage="review", role="review", state="Succeeded")
            finding = must if attempt == 1 else dict(
                must, origin="unresolved", recheck=dict(priorBlockerId=f"R{reviews[0]['execution_id']}-B1",
                                                      trigger="Still triggered", failure="Still fails"))
            row = dict(id=len(self.data["reviews"]) + 1, run_id=1, execution_id=child["id"], task=1,
                       attempt=attempt, approved=0, status="Fail", round=None, reviewer=None,
                       created_at=f"2026-01-0{attempt}T00:00:00Z", findings=json.dumps([finding]))
            self.data["reviews"].append(row)
            reviews.append(row)
        return reviews[0], outer, reviews[1]

    def test_first_repair_finding_validation_shared_fixture(self):
        fixture = Path(__file__).resolve().parents[2] / "tests" / "fixtures" / "first-repair-finding-validation.json"
        for entry in json.loads(fixture.read_text(encoding="utf-8")):
            with self.subTest(case=entry["name"]):
                self.setUp()
                _, _, other = self.first_repair_history()
                findings = json.loads(other["findings"])
                findings[0][entry["field"]] = entry["value"]
                other["findings"] = json.dumps(findings)
                result = self.build()
                metric = self.figure(result, "first-repair resolution")
                observed = int(entry["available"])
                self.assertEqual((1, observed, 1 - observed, observed), tuple(metric[k] for k in (
                    "eligible_population", "observed_denominator", "unknown_count", "unresolved_count")))
                case = result["runs"][0]["first_repair_cases"][0]
                self.assertEqual("unresolved" if observed else "unavailable-repair-review", case["disposition"])
                self.assertEqual({} if observed else {"unavailable-repair-review": 1}, metric["unknown_findings_by_reason"])

    def test_first_repair_finding_validation_normalizes_web_property_names(self):
        _, _, other = self.first_repair_history()
        finding = json.loads(other["findings"])[0]
        finding["RECHECK"] = {key.upper(): value for key, value in finding.pop("recheck").items()}
        finding["LINE"] = "-2147483648"
        finding["CRITERIONEVIDENCE"] = dict(KIND="test", TRIGGER="trigger", FAILURE="failure", INSPECTION=dict(
            RESULT="inspected", INSPECTEDTESTS=["test", None], SEARCHED=None, MISSING="none"))
        finding["PLANCONFLICT"] = dict(TASK="2147483647", OWNER="0", PREREQUISITE="dependency", WHYBEFORE="required")
        finding["MISSINGEXECUTIONEVIDENCE"] = False
        finding = {key.upper(): value for key, value in finding.items()}
        other["findings"] = json.dumps([finding])
        normalized = report.review_findings(other)[0]
        self.assertEqual(-2_147_483_648, normalized["line"])
        self.assertEqual(2_147_483_647, normalized["planConflict"]["task"])
        self.assertEqual("test", normalized["criterionEvidence"]["kind"])
        result = self.build()
        self.assertEqual("unresolved", result["runs"][0]["first_repair_cases"][0]["disposition"])
        self.assertEqual(1, self.figure(result, "first-repair resolution")["observed_denominator"])

    def test_first_repair_finding_validation_rejects_malformed_nested_typed_fields(self):
        variants = [
            ("criterionEvidence", []),
            ("criterionEvidence", dict(kind=False)),
            ("criterionEvidence", dict(trigger=1)),
            ("criterionEvidence", dict(failure={})),
            ("criterionEvidence", dict(inspection="inspection")),
            ("criterionEvidence", dict(inspection=dict(result=[]))),
            ("criterionEvidence", dict(inspection=dict(inspectedTests="test"))),
            ("criterionEvidence", dict(inspection=dict(inspectedTests=[1]))),
            ("criterionEvidence", dict(inspection=dict(searched=True))),
            ("criterionEvidence", dict(inspection=dict(missing=0))),
            ("planConflict", []),
            ("planConflict", dict(task=None)),
            ("planConflict", dict(task=True)),
            ("planConflict", dict(task="1.5")),
            ("planConflict", dict(owner=-2_147_483_649)),
            ("planConflict", dict(prerequisite=[])),
            ("planConflict", dict(whyBefore=1)),
            ("missingExecutionEvidence", None),
        ]
        for field, value in variants:
            with self.subTest(field=field, value=value):
                self.setUp()
                _, _, other = self.first_repair_history()
                finding = json.loads(other["findings"])[0]
                finding[field] = value
                other["findings"] = json.dumps([finding])
                result = self.build()
                self.assertEqual("unavailable-repair-review", result["runs"][0]["first_repair_cases"][0]["disposition"])
                metric = self.figure(result, "first-repair resolution")
                self.assertEqual((0, 1), (metric["observed_denominator"], metric["unknown_count"]))

    def test_first_repair_recheck_requires_exact_link_properties_for_unresolved(self):
        variants = [
            ([], "unavailable-repair-review"),
            (dict(priorBlocker="R2-B1", trigger="trigger", failure="failure"), "no-linked-disposition"),
            (dict(priorBlockerId="R2-B1", trigger="trigger", failures="failure"), "no-linked-disposition"),
            (dict(priorBlockerId="R2-B1", triggers="trigger", failure="failure"), "no-linked-disposition"),
            (dict(priorBlockerId="R2-B1", trigger=None, failure="failure"), "no-linked-disposition"),
            (dict(priorBlockerId="R2-B1", trigger=" ", failure="failure"), "no-linked-disposition"),
            (dict(priorBlockerId="R2-B1", trigger="trigger", failure="failure", extra={"ignored": True}), "unresolved"),
            (dict(priorBlockerId=2, trigger="trigger", failure="failure"), "unavailable-repair-review"),
            (dict(priorBlockerId="R2-B1", trigger=True, failure="failure"), "unavailable-repair-review"),
            (dict(priorBlockerId="R2-B1", trigger="trigger", failure=[]), "unavailable-repair-review"),
        ]
        for recheck, expected in variants:
            with self.subTest(recheck=recheck):
                self.setUp()
                _, _, other = self.first_repair_history()
                finding = json.loads(other["findings"])[0]
                finding["recheck"] = recheck
                other["findings"] = json.dumps([finding])
                result = self.build()
                self.assertEqual(expected, result["runs"][0]["first_repair_cases"][0]["disposition"])
                metric = self.figure(result, "first-repair resolution")
                self.assertEqual(int(expected == "unresolved"), metric["observed_denominator"])
                self.assertEqual(int(expected != "unresolved"), metric["unknown_count"])

    def test_first_repair_duplicate_execution_includes_unnumbered_and_invalid_tasks(self):
        for position in ("source", "next"):
            for task in (None, 0, -1, "1", True, 2_147_483_648, 1, 2):
                with self.subTest(position=position, task=task):
                    self.setUp()
                    first, _, other = self.first_repair_history()
                    row = first if position == "source" else other
                    self.data["reviews"].append(dict(row, id=3, task=task))
                    cases = report.first_repair_cases(1, self.data["reviews"], self.data["tasks"], self.data["executions"])
                    attributed = [c for c in cases if c["task_number"] == 1]
                    reason = "first-review-unavailable" if position == "source" else "ambiguous-repair"
                    self.assertTrue(attributed)
                    self.assertEqual({reason}, {c["disposition"] for c in attributed})
                    self.assertTrue(all(c["next_finding_index"] is None for c in cases))
                    if task != 1 or type(task) is not int:
                        self.assertEqual([3], [c["review_id"] for c in cases
                                               if c["disposition"] == "unattributed-review"])
                    if isinstance(task, str):
                        # Legacy blocker aggregation cannot sort mixed string/integer tasks.
                        continue
                    result = self.build()
                    self.assertEqual(cases, result["runs"][0]["first_repair_cases"])
                    metric = self.figure(result, "first-repair resolution")
                    self.assertEqual(0, metric["observed_denominator"])
                    self.assertEqual(0, metric["unresolved_count"])
                    if task != 1 or type(task) is not int:
                        self.assertEqual(1, metric["excluded_histories_by_reason"]["unattributed-review"])
                    if position == "source":
                        self.assertEqual(0, metric["eligible_population"])
                        self.assertEqual(len(attributed), metric["excluded_histories_by_reason"][reason])
                    else:
                        self.assertEqual(1, metric["eligible_population"])
                        self.assertEqual({reason: 1}, metric["unknown_findings_by_reason"])

    def test_first_repair_duplicate_execution_ignores_other_runs_panel_and_final_reviews(self):
        for position in ("source", "next"):
            for kind in ("other-run", "panel-reviewer", "panel-round", "final"):
                with self.subTest(position=position, kind=kind):
                    self.setUp()
                    first, _, other = self.first_repair_history()
                    row = first if position == "source" else other
                    duplicate = dict(row, id=3, task=None)
                    if kind == "other-run":
                        self.run_row(2)
                        duplicate["run_id"] = 2
                    elif kind == "panel-reviewer":
                        duplicate["reviewer"] = "panel"
                    elif kind == "panel-round":
                        duplicate["round"] = 1
                    else:
                        final = self.execution(stage="final-review", role="review", state="Succeeded")
                        duplicate["execution_id"] = final["id"]
                    self.data["reviews"].append(duplicate)
                    cases = self.build()["runs"][0]["first_repair_cases"]
                    self.assertEqual(1, len(cases))
                    self.assertEqual("unresolved", cases[0]["disposition"])
                    self.assertEqual(0, cases[0]["next_finding_index"])

    def test_first_repair_failed_restart_overrides_linked_rejection_but_ordinary_failure_is_evaluable(self):
        for error, expected in (("factory restarted", "interrupted-repair"),
                                ("Review found 1 blocking finding.", "unresolved"),
                                ("factory restarted.", "unresolved")):
            with self.subTest(error=error):
                self.setUp()
                first, repair, other = self.first_repair_history()
                repair["error"] = error
                result = self.build()
                cases = result["runs"][0]["first_repair_cases"]
                self.assertEqual(1, len(cases))
                case = cases[0]
                self.assertEqual(expected, case["disposition"])
                self.assertEqual(first["id"], case["review_id"])
                self.assertEqual(repair["id"], case["repair_execution_id"])
                metric = self.figure(result, "first-repair resolution")
                self.assertEqual(1, metric["eligible_population"])
                if expected == "interrupted-repair":
                    self.assertIsNone(case["next_review_id"])
                    self.assertIsNone(case["next_finding_index"])
                    self.assertEqual(0, metric["observed_denominator"])
                    self.assertEqual(0, metric["unresolved_count"])
                    self.assertEqual({expected: 1}, metric["unknown_findings_by_reason"])
                else:
                    self.assertEqual(other["id"], case["next_review_id"])
                    self.assertEqual(0, case["next_finding_index"])
                    self.assertEqual(1, metric["observed_denominator"])
                    self.assertEqual(1, metric["unresolved_count"])
                    self.assertEqual({}, metric["unknown_findings_by_reason"])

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
        for rid in (1, 2):
            self.run_row(rid, state="Succeeded" if rid == 1 else "Failed")
            self.task(rid)
            must = dict(severity="must", problem="PRIVATE-FINDING", file="PRIVATE-PATH", criterion="AC1")
            for attempt in (1, 2):
                self.execution(rid, task=1, attempt=attempt, state="Failed" if rid == 2 or attempt == 1 else "Succeeded")
                x = self.execution(rid, task=1, attempt=attempt, stage="review", role="review", state="Succeeded")
                if attempt == 1:
                    source = x["id"]
                    findings = [must] * 5 if rid == 1 else [dict(must, severity="should"), must, must]
                elif rid == 1:
                    findings = []
                else:
                    findings = [dict(must, origin="unresolved", recheck=dict(priorBlockerId=f"R{source}-B1",
                                                                            trigger="PRIVATE-TRIGGER", failure="PRIVATE-FAILURE"))]
                self.data["reviews"].append(dict(id=x["id"] + 100, run_id=rid, execution_id=x["id"], task=1,
                                                 attempt=attempt, approved=int(rid == 1 and attempt == 2),
                                                 created_at=f"2026-01-0{attempt}T00:00:00Z", findings=json.dumps(findings)))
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
            self.assertEqual(self.build([1]), report.build_report(loaded, [1]))
            command = [sys.executable, str(SPEC.origin), str(snap), "--runs", "[1]"]
            first = subprocess.run(command, capture_output=True, check=True).stdout
            self.assertEqual(first, subprocess.run(command, capture_output=True, check=True).stdout)
            approval_only = json.loads(first)
            self.assertEqual(self.build([1]), approval_only)
            keys = ("eligible_population", "observed_denominator", "unknown_count", "numerator", "value")
            metric = self.figure(approval_only, "first-repair resolution")
            self.assertEqual((5, 0, 5, 0, None), tuple(metric[k] for k in keys))
            self.assertEqual({}, metric["excluded_histories_by_reason"])
            self.assertEqual({"no-linked-disposition": 5}, metric["unknown_findings_by_reason"])
            self.assertEqual([(102, 2, i, 104, "no-linked-disposition") for i in range(5)], [
                (c["review_id"], c["review_execution_id"], c["finding_index"], c["next_review_id"], c["disposition"])
                for c in approval_only["runs"][0]["first_repair_cases"]])
            command[-1] = "[2]"
            linked = json.loads(subprocess.run(command, capture_output=True, check=True).stdout)
            metric = self.figure(linked, "first-repair resolution")
            self.assertEqual((2, 1, 1, 0, 0), tuple(metric[k] for k in keys))
            self.assertEqual(1, metric["unresolved_count"])
            self.assertEqual([(1, "unresolved", 0), (2, "no-linked-disposition", None)], [
                (c["finding_index"], c["disposition"], c["next_finding_index"])
                for c in linked["runs"][0]["first_repair_cases"]])
            self.assertNotIn("PRIVATE-", json.dumps(linked["runs"][0]["first_repair_cases"]))
            self.assertEqual(before, snap.read_bytes())
            with self.assertRaises(ValueError):
                report.snapshot(source, snap)
            missing = subprocess.run([sys.executable, str(SPEC.origin), str(source.parent / "missing.db"), "--runs", "[]"], capture_output=True)
            self.assertNotEqual(0, missing.returncode)
            self.assertFalse((source.parent / "missing.db").exists())


class ConvergenceTests(unittest.TestCase):
    """Production-shaped rows: outer attempts differ from child/correction executions."""

    run_row = ReliabilityTests.run_row
    task = ReliabilityTests.task
    execution = ReliabilityTests.execution
    feedback = ReliabilityTests.feedback
    build = ReliabilityTests.build

    def setUp(self):
        ReliabilityTests.setUp(self)
        self.run_row()
        self.task()

    def outer(self, attempt, **values):
        defaults = dict(task=1, attempt=attempt, role="implement", error="Handoff rejected.",
                        started_at=f"2026-01-{attempt:02}T00:00:00Z", finished_at=f"2026-01-{attempt:02}T00:10:00Z")
        defaults.update(values)
        return self.execution(**defaults)

    def ordinary_review(self, attempt, findings, approved=0, **values):
        child = self.execution(task=1, attempt=attempt, stage="review", role="review", state="Succeeded",
                               started_at=f"2026-01-{attempt:02}T00:01:00Z", finished_at=f"2026-01-{attempt:02}T00:02:00Z")
        row = dict(id=len(self.data["reviews"]) + 1, run_id=1, execution_id=child["id"], task=1,
                   attempt=attempt, approved=approved, status="Pass" if approved else "Fail", round=None,
                   reviewer=None, created_at=f"2026-01-{attempt:02}T00:03:00Z", findings=json.dumps(findings))
        row.update(values)
        self.data["reviews"].append(row)
        return row

    def must(self, prior=None, ordinal=1, **values):
        finding = dict(severity="must", problem="PRIVATE-PROBLEM", file="PRIVATE-FILE", rule="R1", criterion="AC1")
        if prior is not None:
            finding.update(origin="unresolved", recheck=dict(priorBlockerId=f"R{prior['execution_id']}-B{ordinal}",
                                                            trigger="PRIVATE-TRIGGER", failure="PRIVATE-FAILURE"))
        finding.update(values)
        return finding

    def handoff(self, outer, source, *, tree="PRIVATE-TREE-A", unfinished=False, ids=None, **values):
        if ids is None:
            ids = [f"R{source['execution_id']}-B{i}" for i, _ in enumerate(
                [f for f in json.loads(source["findings"]) if f["severity"].lower() == "must"], 1)]
        body = dict(attempt=outer["attempt"], source="task-review-handoff",
                    reason="unfinished-handoff" if unfinished else "blocked-handoff", summary="PRIVATE-SUMMARY",
                    details="PRIVATE-DETAILS", changedFiles=["PRIVATE-FILE"], reviewExecutionId=source["execution_id"],
                    blockedCandidateTree=tree)
        body["unfinishedIds" if unfinished else "blockedIds"] = ids
        body.update(values)
        return self.feedback(task=outer["task"], attempt=outer["attempt"], body=body)

    def projection(self):
        return report.convergence_cases(1, self.data["reviews"], self.data["tasks"], self.data["executions"],
                                        self.data["attempt_feedback"])

    def candidate_pair(self, **current):
        if not current.get("unfinished", False):
            current.setdefault("blockedComparison", "unchanged")
        self.outer(1)
        source = self.ordinary_review(1, [self.must(), self.must()])
        first = self.outer(2)
        prior = self.handoff(first, source, unfinished=current.get("unfinished", False))
        second = self.outer(3)
        final = self.handoff(second, source, **current)
        return source, first, prior, second, final

    def last_repair(self):
        return self.projection()["repair_cases"][-1]

    def mutate_body(self, row, **values):
        body = json.loads(row["json"])
        body.update(values)
        row["json"] = json.dumps(body)

    def test_convergence_linked_six_five_five_five_counts_observations(self):
        previous = None
        for attempt, count in enumerate((6, 5, 5, 5), 1):
            self.outer(attempt)
            # Include a Should before the Must checklist: link ordinals and finding indices differ.
            previous = self.ordinary_review(attempt, [self.must(severity="should")] + [
                self.must(previous, i) for i in range(1, count + 1)])
        result = self.build()
        metric = result["convergence"]
        self.assertEqual(15, metric["linked_recurring_findings"])
        self.assertEqual((0, 0), (metric["unknown_recurrence_findings"], metric["excluded_recurrence_reviews"]))
        cases = result["runs"][0]["convergence_cases"]["recurrence_cases"]
        self.assertEqual(15, len(cases))
        self.assertEqual([1, 2, 3, 4, 5] * 3, [c["finding_index"] for c in cases])
        self.assertEqual([1, 2, 3, 4, 5] * 3, [c["prior_finding_index"] for c in cases])
        self.assertEqual(3, metric["repair_attempts"])
        self.assertEqual(3, metric["unknown_repair_attempts"])
        self.assertNotIn("PRIVATE-", json.dumps(result["runs"][0]["convergence_cases"]))
        self.assertNotIn("resolution", json.dumps(metric))

    def test_convergence_approval_has_no_individual_resolution_or_recurrence(self):
        self.outer(1)
        self.ordinary_review(1, [self.must()] * 5)
        self.outer(2)
        self.ordinary_review(2, [], approved=1)
        result = self.build()
        self.assertEqual([], result["runs"][0]["convergence_cases"]["recurrence_cases"])
        self.assertEqual(0, result["convergence"]["linked_recurring_findings"])
        self.assertEqual(0, result["convergence"]["unknown_recurrence_findings"])

    def test_convergence_prose_counts_and_nonexact_links_are_not_links(self):
        for variant in (None, "same-count-different-findings", "prose", "older", "should", "whitespace", "origin", "blank-trigger"):
            with self.subTest(variant=variant):
                self.setUp()
                first = self.ordinary_review(1, [self.must(severity="should"), self.must()])
                second = self.ordinary_review(2, [self.must(first)])
                finding = self.must(second)
                if variant is None:
                    finding = self.must()  # repeated wording/file/count
                elif variant == "same-count-different-findings":
                    finding = self.must(problem="Different finding", file="other")
                elif variant == "prose":
                    finding["recheck"]["priorBlockerId"] = "same AC1 and one blocker"
                elif variant == "older":
                    finding["recheck"]["priorBlockerId"] = f"R{first['execution_id']}-B1"
                elif variant == "should":
                    finding["recheck"]["priorBlockerId"] = f"R{second['execution_id']}-B2"
                elif variant == "whitespace":
                    finding["recheck"]["priorBlockerId"] += " "
                elif variant == "origin":
                    finding["origin"] = "new"
                else:
                    finding["recheck"]["trigger"] = " "
                self.ordinary_review(3, [finding])
                cases = self.projection()["recurrence_cases"]
                self.assertEqual("linked-recurrence", cases[0]["disposition"])
                self.assertEqual("no-linked-disposition", cases[1]["disposition"])
                self.assertIsNone(cases[1]["prior_finding_index"])
                self.assertEqual([], self.projection()["repair_cases"])

    def test_convergence_bijection_is_must_only_and_findings_use_typed_validation(self):
        first = self.ordinary_review(1, [self.must(severity="should"), self.must()])
        other = self.ordinary_review(2, [self.must(first), self.must(first)])
        self.assertEqual(["ambiguous-link"] * 2, [c["disposition"] for c in self.projection()["recurrence_cases"]])
        other["findings"] = json.dumps([self.must(first, severity="should"), self.must(first)])
        case = self.projection()["recurrence_cases"][0]
        self.assertEqual(("linked-recurrence", 1, 1), (case["disposition"], case["finding_index"], case["prior_finding_index"]))
        fixture = Path(__file__).resolve().parents[2] / "tests" / "fixtures" / "first-repair-finding-validation.json"
        for entry in json.loads(fixture.read_text(encoding="utf-8")):
            with self.subTest(validation=entry["name"]):
                finding = self.must(first)
                finding[entry["field"]] = entry["value"]
                other["findings"] = json.dumps([finding])
                case = self.projection()["recurrence_cases"][0]
                self.assertEqual("linked-recurrence" if entry["available"] else "unavailable-review", case["disposition"])
                self.assertEqual(0 if entry["available"] else None, case["finding_index"])

    def test_convergence_invalid_and_missing_review_barriers_never_skip(self):
        for kind in ("malformed", "invalid-nested", "missing-dispatch-row", "unnumbered", "wrong-execution-task",
                     "failed-review-execution", "wrong-attempt", "bad-time", "inconsistent-verdict"):
            with self.subTest(kind=kind):
                self.setUp()
                first = self.ordinary_review(1, [self.must()])
                barrier = self.ordinary_review(2, [self.must(first)])
                self.ordinary_review(3, [self.must(first)])
                if kind == "malformed":
                    barrier["findings"] = "unreadable"
                elif kind == "invalid-nested":
                    barrier["findings"] = json.dumps([self.must(first, criterionEvidence=dict(kind=True))])
                elif kind == "missing-dispatch-row":
                    self.data["reviews"].remove(barrier)
                elif kind == "unnumbered":
                    barrier["task"] = None
                elif kind == "wrong-execution-task":
                    self.data["executions"][1]["task"] = 2
                elif kind == "failed-review-execution":
                    self.data["executions"][1]["state"] = "Failed"
                elif kind == "wrong-attempt":
                    barrier["attempt"] = 7
                elif kind == "bad-time":
                    barrier["created_at"] = "bad"
                else:
                    barrier["approved"] = 1
                cases = self.projection()["recurrence_cases"]
                self.assertEqual("unavailable-predecessor", cases[-1]["disposition"])
                self.assertIsNone(cases[-1]["prior_finding_index"])
                self.assertEqual(1 if kind == "missing-dispatch-row" else 2, len(cases))
                if kind != "missing-dispatch-row":
                    self.assertIsNone(cases[0]["finding_index"])

    def test_convergence_duplicate_reviews_include_unattributed_execution_duplicates(self):
        for position in ("source", "current"):
            for task in (1, None, 0, "1", True, 2_147_483_648, 2):
                with self.subTest(position=position, task=task):
                    self.setUp()
                    first = self.ordinary_review(1, [self.must()])
                    other = self.ordinary_review(2, [self.must(first)])
                    self.data["reviews"].append(dict(first if position == "source" else other, id=3, task=task))
                    cases = self.projection()["recurrence_cases"]
                    self.assertFalse(any(c["disposition"] == "linked-recurrence" for c in cases))
                    if position == "source":
                        current = next(c for c in cases if c["review_id"] == other["id"])
                        self.assertEqual("unavailable-predecessor", current["disposition"])
                    else:
                        current = next(c for c in cases if c["review_id"] == other["id"])
                        self.assertEqual("unavailable-review", current["disposition"])
                        self.assertIsNone(current["finding_index"])

    def test_convergence_initial_inconsistent_review_is_excluded_and_approval_is_empty(self):
        row = self.ordinary_review(1, [self.must()], approved=1)
        self.assertEqual("unavailable-review", self.projection()["recurrence_cases"][0]["disposition"])
        row["findings"] = "[]"
        self.assertEqual([], self.projection()["recurrence_cases"])

    def test_convergence_candidate_trees_changed_unchanged_unavailable_labels_and_pure_unfinished(self):
        for unfinished, tree, label, expected in (
                (False, "PRIVATE-TREE-A", "unchanged", "unchanged-candidate"),
                (False, "PRIVATE-TREE-B", "changed", "changed-candidate"),
                (False, "PRIVATE-TREE-B", "unavailable", "changed-candidate"),
                (True, "PRIVATE-TREE-A", None, "unchanged-candidate"),
                (True, "PRIVATE-TREE-B", None, "changed-candidate")):
            with self.subTest(unfinished=unfinished, tree=tree, label=label):
                self.setUp()
                values = dict(unfinished=unfinished, tree=tree)
                if label is not None:
                    values["blockedComparison"] = label
                if label == "changed":
                    values["blockedRepairDelta"] = "PRIVATE-DIFF"
                source, first, prior, second, final = self.candidate_pair(**values)
                cases = self.projection()["repair_cases"]
                self.assertEqual(["missing-prior-repair", expected], [c["disposition"] for c in cases])
                self.assertEqual(dict(run_id=1, task_number=1, execution_id=second["id"], prior_execution_id=first["id"],
                                      source_review_execution_id=source["execution_id"], feedback_id=final["id"],
                                      prior_feedback_id=prior["id"], disposition=expected), cases[-1])
                result = self.build()
                metric = result["convergence"]
                self.assertEqual((2, 1), (metric["repair_attempts"], metric["unknown_repair_attempts"]))
                self.assertEqual(1, metric["unchanged_candidate_attempts"] + metric["changed_candidate_attempts"])
                self.assertEqual({"missing-prior-repair": 1}, metric["unknown_repairs_by_reason"])
                self.assertNotIn("PRIVATE-", json.dumps(result["runs"][0]["convergence_cases"]))
                self.assertEqual([], self.projection()["recurrence_cases"])

    def test_convergence_incomplete_blocked_subsets_and_invalid_id_arrays_are_unknown(self):
        for kind in ("subset", "duplicates", "foreign", "blank", "prose-count", "fabricated-mixed", "missing"):
            with self.subTest(kind=kind):
                self.setUp()
                source, _, _, _, final = self.candidate_pair()
                ids = [f"R{source['execution_id']}-B1", f"R{source['execution_id']}-B2"]
                body = json.loads(final["json"])
                if kind == "subset":
                    # Actual blocked producer puts unfinished text only in details, not unfinishedIds.
                    body["blockedIds"] = ids[:1]
                    body["details"] += f"\n{ids[1]}: remaining work: PRIVATE-CLAIM"
                elif kind == "duplicates":
                    body["blockedIds"] = ids + ids[:1]
                elif kind == "foreign":
                    body["blockedIds"] = [ids[0], "R999-B2"]
                elif kind == "blank":
                    body["blockedIds"] = [ids[0], " "]
                elif kind == "prose-count":
                    body["blockedIds"] = ["2 blockers remain"]
                elif kind == "fabricated-mixed":
                    body["blockedIds"], body["unfinishedIds"] = ids[:1], ids[1:]
                else:
                    del body["blockedIds"]
                final["json"] = json.dumps(body)
                self.assertEqual("incomplete-open-set", self.last_repair()["disposition"])

    def test_convergence_missing_trees_and_contradictory_labels_never_prove_unchanged(self):
        for values, expected in (
                (dict(blockedComparison=None), "contradictory-comparison"),
                (dict(blockedComparison="unavailable"), "contradictory-comparison"),
                (dict(blockedCandidateTree=None, blockedComparison="unchanged"), "missing-snapshot"),
                (dict(blockedCandidateTree=" "), "missing-snapshot"),
                (dict(blockedComparison="changed", blockedRepairDelta="PRIVATE-DIFF"), "contradictory-comparison"),
                (dict(blockedCandidateTree="PRIVATE-TREE-B", blockedComparison="unchanged"), "contradictory-comparison"),
                (dict(blockedComparison="changed"), "contradictory-comparison"),
                (dict(blockedComparison="unchanged", blockedRepairDelta="PRIVATE-DIFF"), "contradictory-comparison"),
                (dict(blockedComparison="other"), "contradictory-comparison")):
            with self.subTest(values=values):
                self.setUp()
                *_, final = self.candidate_pair()
                self.mutate_body(final, **values)
                self.assertEqual(expected, self.last_repair()["disposition"])

    def test_convergence_corrections_are_not_outer_attempts_or_rejection_barriers(self):
        source, _, _, outer, final = self.candidate_pair(blockedComparison="unchanged")
        final["id"] = 10
        correction = self.execution(task=1, attempt=3, stage="handoff-correction", role="implement", state="Succeeded")
        reservation = self.feedback(task=1, attempt=3, body=dict(attempt=3, source="task-review-handoff",
                                                               reason="handoff-correction-requested", reviewExecutionId=source["execution_id"]))
        self.assertEqual("unchanged-candidate", self.last_repair()["disposition"])
        self.assertEqual(2, len(self.projection()["repair_cases"]))
        self.assertNotIn(correction["id"], [c["execution_id"] for c in self.projection()["repair_cases"]])
        reservation["id"] = 11  # Even a later correction reservation cannot replace the terminal rejection.
        self.assertEqual("unchanged-candidate", self.last_repair()["disposition"])
        reservation["id"] = 2
        # Every other rejection between the terminal handoffs is a barrier, even if the current pass later ends in a handoff.
        self.mutate_body(reservation, reason="incomplete-handoff")
        self.assertEqual("intervening-rejection", self.last_repair()["disposition"])
        reservation["id"] = 11  # terminal handoff is no longer the last rejection for this attempt
        self.assertEqual("intervening-rejection", self.last_repair()["disposition"])
        self.assertEqual(final["id"], self.last_repair()["feedback_id"])

    def test_convergence_correction_reservation_requires_matching_exact_sql_and_json_attempts(self):
        for sql_attempt, json_attempt, source, reason, expected in (
                (3, 3, "task-review-handoff", "handoff-correction-requested", "unchanged-candidate"),
                (3, "3", "task-review-handoff", "handoff-correction-requested", "unchanged-candidate"),
                (4, 3, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                (3, 4, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                (0, 3, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                (None, 3, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                ("3", 3, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                (3, None, "task-review-handoff", "handoff-correction-requested", "intervening-rejection"),
                (3, 3, "other-source", "handoff-correction-requested", "intervening-rejection"),
                (3, 3, "task-review-handoff", "other-reason", "intervening-rejection")):
            with self.subTest(sql_attempt=sql_attempt, json_attempt=json_attempt, source=source, reason=reason):
                self.setUp()
                review, _, prior, _, final = self.candidate_pair()
                final["id"] = 10
                self.feedback(task=1, attempt=sql_attempt, body=dict(
                    attempt=json_attempt, source=source, reason=reason, reviewExecutionId=review["execution_id"]))
                case = self.last_repair()
                self.assertEqual(expected, case["disposition"])
                self.assertEqual((prior["id"], final["id"]), (case["prior_feedback_id"], case["feedback_id"]))
                metric = self.build()["convergence"]
                self.assertEqual(int(expected == "unchanged-candidate"), metric["unchanged_candidate_attempts"])
                self.assertEqual(0 if expected == "unchanged-candidate" else 1,
                                 metric["unknown_repairs_by_reason"].get("intervening-rejection", 0))

    def test_convergence_invalid_feedback_task_does_not_create_current_task_barrier(self):
        for task in (1, "1", 1.0, True, None, 0, 2_147_483_648):
            with self.subTest(task=task, storage_type=type(task).__name__):
                self.setUp()
                review, _, _, _, final = self.candidate_pair()
                final["id"] = 10
                # The mismatched reservation is a barrier only with exact current-task attribution.
                self.feedback(task=task, attempt=3, body=dict(attempt=4, source="task-review-handoff",
                    reason="handoff-correction-requested", reviewExecutionId=review["execution_id"]))
                self.assertEqual("intervening-rejection" if type(task) is int and task == 1 else "unchanged-candidate",
                                 self.last_repair()["disposition"])

    def test_convergence_unmatched_identity_and_duplicate_feedback_are_unknown(self):
        for kind in ("wrong-source", "wrong-task", "wrong-run", "wrong-step", "wrong-attempt", "json-attempt", "duplicate"):
            with self.subTest(kind=kind):
                self.setUp()
                *_, final = self.candidate_pair()
                if kind == "wrong-source":
                    self.mutate_body(final, reviewExecutionId=999)
                elif kind == "wrong-task":
                    final["task"] = 2
                elif kind == "wrong-run":
                    final["run_id"] = 2
                elif kind == "wrong-step":
                    final["step"] = "review"
                elif kind == "wrong-attempt":
                    final["attempt"] = 4
                elif kind == "json-attempt":
                    self.mutate_body(final, attempt=4)
                else:
                    self.data["attempt_feedback"].append(dict(final, id=9))
                self.assertEqual("unmatched-feedback", self.last_repair()["disposition"])

    def test_convergence_reused_attempt_and_nonconsecutive_passes_are_unknown(self):
        for kind in ("retry", "gap", "invalid"):
            with self.subTest(kind=kind):
                self.setUp()
                _, first, _, current, _ = self.candidate_pair()
                if kind == "retry":
                    self.execution(stage="retry", role="factory", state="Succeeded")
                    self.outer(2)
                elif kind == "gap":
                    first["attempt"] = 1
                else:
                    first["attempt"] = "2"
                self.assertFalse(any(c["disposition"] in ("unchanged-candidate", "changed-candidate")
                                     for c in self.projection()["repair_cases"]))
                self.assertIn("ambiguous-attempt", [c["disposition"] for c in self.projection()["repair_cases"]])

    def test_convergence_interrupted_pass_and_missing_execution_intervals_are_unknown(self):
        for position in ("previous", "current"):
            for field, value in (("state", "Running"), ("state", "Stopped"), ("state", "Limited"),
                                 ("state", "Succeeded"), ("error", "factory restarted"), ("finished_at", None),
                                 ("started_at", "bad"), ("finished_at", "2025-01-01T00:00:00Z")):
                with self.subTest(position=position, field=field, value=value):
                    self.setUp()
                    _, first, _, second, _ = self.candidate_pair()
                    (first if position == "previous" else second)[field] = value
                    self.assertEqual("interrupted-repair", self.last_repair()["disposition"])

    def test_convergence_producer_transition_from_unfinished_to_blocked_allows_null_comparison(self):
        source, _, prior, _, _ = self.candidate_pair(blockedComparison=None)
        self.assertEqual("contradictory-comparison", self.last_repair()["disposition"])
        body = json.loads(prior["json"])
        body["reason"] = "unfinished-handoff"
        body["unfinishedIds"] = body.pop("blockedIds")
        prior["json"] = json.dumps(body)
        self.assertEqual("unchanged-candidate", self.last_repair()["disposition"])

    def test_convergence_persisted_timestamp_order_and_attempt_order_are_required(self):
        for kind, expected in (("source-after-current-start", "unavailable-source-review"),
                               ("source-after-prior-start", "unavailable-source-review"),
                               ("overlapping-outers", "interrupted-repair")):
            with self.subTest(kind=kind):
                self.setUp()
                source, first, _, current, _ = self.candidate_pair()
                if kind == "source-after-current-start":
                    source["created_at"] = "2026-01-03T00:01:00Z"
                elif kind == "source-after-prior-start":
                    source["created_at"] = "2026-01-02T00:01:00Z"
                else:
                    first["finished_at"] = "2026-01-03T00:01:00Z"
                self.assertEqual(expected, self.last_repair()["disposition"])
        for kind in ("source-unfinished", "source-reversed-interval", "review-before-execution-end",
                     "equal-review-time", "nonincreasing-attempt"):
            with self.subTest(kind=kind):
                self.setUp()
                first = self.ordinary_review(1, [self.must()])
                current = self.ordinary_review(2, [self.must(first)])
                if kind == "source-unfinished":
                    self.data["executions"][0]["finished_at"] = None
                elif kind == "source-reversed-interval":
                    self.data["executions"][0]["finished_at"] = "2025-01-01T00:00:00Z"
                elif kind == "review-before-execution-end":
                    first["created_at"] = "2026-01-01T00:00:00Z"
                elif kind == "equal-review-time":
                    first["created_at"] = current["created_at"]
                else:
                    first["attempt"] = self.data["executions"][0]["attempt"] = 2
                result = self.build()
                cases = result["runs"][0]["convergence_cases"]["recurrence_cases"]
                self.assertEqual("unavailable-predecessor", cases[-1]["disposition"])
                self.assertEqual({"unavailable-predecessor": 1}, result["convergence"]["unknown_recurrence_by_reason"])
                expected_excluded = {"unavailable-review": 1} if kind in (
                    "source-unfinished", "source-reversed-interval", "review-before-execution-end") else {}
                self.assertEqual(expected_excluded, result["convergence"]["excluded_reviews_by_reason"])

    def test_convergence_missing_review_dispatch_is_also_a_source_barrier(self):
        source, *_ = self.candidate_pair()
        barrier = self.execution(task=1, attempt=3, stage="review", role="review", state="Failed")
        outer = self.outer(4)
        self.handoff(outer, source)
        case = self.last_repair()
        self.assertEqual("unavailable-source-review", case["disposition"])
        self.assertEqual(barrier["id"], case["source_review_execution_id"])

    def test_convergence_new_source_review_prevents_cross_source_pair(self):
        source, _, _, _, _ = self.candidate_pair()
        next_source = self.ordinary_review(3, [self.must(source)])
        outer = self.outer(4)
        self.handoff(outer, next_source)
        self.assertEqual("missing-prior-repair", self.last_repair()["disposition"])
        next_source["findings"] = "bad"
        self.assertEqual("unavailable-source-review", self.last_repair()["disposition"])

    def test_convergence_empty_legacy_unattributed_panel_and_other_run_scope(self):
        self.assertEqual(dict(recurrence_cases=[], repair_cases=[]), self.projection())
        self.outer(1)
        self.assertEqual([], self.projection()["repair_cases"])
        self.outer(2)
        self.assertEqual("missing-source-review", self.last_repair()["disposition"])
        self.data["executions"][-1]["task"] = None
        self.assertIsNone(self.last_repair()["task_number"])
        self.assertEqual("missing-source-review", self.last_repair()["disposition"])
        empty = self.build([])["convergence"]
        self.assertTrue(all(v == 0 if isinstance(v, int) else v == {} for v in empty.values()))
        self.setUp()
        source, *_ = self.candidate_pair()
        for task in self.data["tasks"]:
            task["fix_round"] = 1
        self.assertEqual(dict(recurrence_cases=[], repair_cases=[]), self.projection())
        self.data["tasks"][0]["fix_round"] = None
        before = self.projection()
        # Other runs, panels, and unrelated task-null final reviews do not poison duplicate identity.
        self.data["reviews"].extend([dict(source, id=90, run_id=2), dict(source, id=91, reviewer="panel"),
                                     dict(source, id=92, round=1)])
        final = self.execution(stage="final-review", role="review", state="Succeeded")
        self.data["reviews"].append(dict(source, id=93, task=None, execution_id=final["id"]))
        self.assertEqual(before, self.projection())
        self.data["executions"][1]["run_id"] = 2
        self.assertEqual("unavailable-source-review", self.last_repair()["disposition"])


if __name__ == "__main__":
    unittest.main()
