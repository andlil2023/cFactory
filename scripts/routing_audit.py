#!/usr/bin/env python3
"""Audit observed work by stage for explicit run IDs in a private factory SQLite snapshot."""
import argparse
from collections import defaultdict
from contextlib import closing
import json
from pathlib import Path
import re
import sqlite3

from run_reliability import document, verification


# Categorize the recorded policy reason; never copy changed paths, globs or unknown prose.
def reason_fields(reason):
    if match := re.fullmatch(r"Retained from round (\d+) despite no current path or specification match\.", reason):
        return dict(reason="retained", from_round=int(match[1]))
    if reason.startswith("Changed file '"):
        return dict(reason="path-match")
    return dict(reason={
        "Changed files unavailable or empty; selecting conservatively.": "path-fallback",
        "Mentioned in specification summary or criterion text.": "specification",
        "Always selected by default.": "default",
        "Acceptance is ineligible without criteria.": "no-criteria",
        "No changed file or specification text matched.": "no-match",
    }.get(reason, "unknown"))


def committed_plan(db, execution_id):
    payloads = db.execute("SELECT text FROM output_events WHERE execution_id=? AND kind='review-routing'", (execution_id,)).fetchall()
    try:
        (payload,) = payloads
        plan = json.loads(payload[0])
        number = plan["Round"]
        if type(number) is not int or number < 1 or not isinstance(plan["Decisions"], list):
            raise ValueError()
        decisions = []
        for d in plan["Decisions"]:
            if not isinstance(d["Name"], str) or type(d["Selected"]) is not bool or not isinstance(d["Reason"], str):
                raise ValueError()
            decisions.append(dict(reviewer=d["Name"], selected=d["Selected"], **reason_fields(d["Reason"])))
        return number, decisions
    except (ValueError, KeyError, TypeError):
        raise ValueError(f"unreadable committed routing plan at execution {execution_id}") from None


def sent_back_reviews(selected):
    """Keep the source review IDs, not criterion text, findings or the operator's note."""
    refs = document(selected, list)
    if refs is None or any(not isinstance(ref, str) or not re.fullmatch(r"[0-9]+:.+", ref) for ref in refs):
        return None
    return sorted({int(ref.split(":", 1)[0]) for ref in refs})


def audit_run(db, run):
    rid = run["id"]

    def rows(sql):
        return [dict(row) for row in db.execute(sql, (rid,))]

    tasks = rows("SELECT number, plan, state, fix_round FROM tasks WHERE run_id=? ORDER BY number")
    task_kind = {t["number"]: "ordinary" if t["fix_round"] is None else "final-review-fix" for t in tasks}
    executions = rows("SELECT id, stage, role, task, attempt, state, cost_usd FROM executions WHERE run_id=? ORDER BY id")
    stages = {s: [] for s in ("implement", "implement-repair", "review", "handoff-correction", "replan", "retry")}
    rounds = defaultdict(lambda: dict(routing_execution=None, decisions=None, dispatches=[], verdicts=[]))
    for e in executions:
        stage = e["stage"]
        if stage == "review-routing" and e["role"] == "factory" and e["state"] == "Succeeded":
            number, decisions = committed_plan(db, e["id"])
            if rounds[number]["routing_execution"] is not None:
                raise ValueError(f"multiple committed plans for run {rid} round {number}")
            rounds[number].update(routing_execution=e["id"], decisions=decisions)
        elif e["role"] == "review" and e["task"] is None and (match := re.fullmatch(r"review:(.+)#([1-9]\d*)", stage)):
            rounds[int(match[2])]["dispatches"].append(dict(execution=e["id"], reviewer=match[1], state=e["state"], usd=e["cost_usd"]))
        elif stage in stages and (stage != "retry" or (e["role"] == "factory" and e["state"] == "Succeeded")):
            stages[stage].append(dict(execution=e["id"], task=e["task"], task_kind=task_kind.get(e["task"]),
                                      attempt=e["attempt"], state=e["state"], usd=e["cost_usd"]))

    for v in rows("SELECT id, round, reviewer, status, execution_id FROM reviews WHERE run_id=? AND round IS NOT NULL AND reviewer IS NOT NULL ORDER BY id"):
        rounds[v.pop("round")]["verdicts"].append(v)
    for row in rows("SELECT round, selected FROM review_decisions WHERE run_id=? AND action='SendBack' ORDER BY id"):
        rounds[row["round"]]["sent_back_review_ids"] = sent_back_reviews(row["selected"])
    for row in rows("SELECT round FROM legacy_review_round_evidence WHERE run_id=? AND completed=1"):
        rounds[row["round"]]["confirmed_empty_legacy_completion"] = True

    # Use exactly the reliability report's interval accounting, but omit command names and output.
    events = defaultdict(list)
    for o in rows("""SELECT o.execution_id, o.seq, o.at, o.kind, o.text FROM output_events o
                     JOIN executions e ON e.id=o.execution_id WHERE e.run_id=? AND o.kind='system' AND o.text LIKE 'verify %'
                     ORDER BY o.execution_id, o.seq"""):
        events[o["execution_id"]].append(o)
    timing = verification(executions, events)
    task_verdicts = rows("""SELECT task, attempt, execution_id, approved FROM reviews
                           WHERE run_id=? AND task IS NOT NULL AND reviewer IS NULL AND round IS NULL ORDER BY id""")
    interventions = rows("SELECT id FROM interventions WHERE run_id=? AND kind='retry' ORDER BY id")
    return dict(id=rid, state=run["state"], base_commit=run["base_commit"], commit_sha=run["commit_sha"],
                tasks=tasks, stages=stages, task_verdicts=task_verdicts,
                replan_decisions=rows("SELECT execution_id, failed_task, solvable FROM replans WHERE run_id=? ORDER BY execution_id"),
                retry_intervention_ids=[i["id"] for i in interventions],
                operator_retried=True if stages["retry"] or interventions else False if run["metrics_recorded"] else None,
                panel_rounds=[dict(round=n, **r) for n, r in sorted(rounds.items())],
                observed_verification_minutes=timing["observed_minutes"], paired_verification_stream=timing["complete"])


def observed_totals(runs):
    attempts = [e for run in runs for e in run['stages']['implement']]
    rounds = [r for run in runs for r in run['panel_rounds']]
    retained = []
    unknown_reason = 0
    for r in rounds:
        reasons = {d['reviewer'].casefold(): d['reason'] for d in r['decisions'] or [] if d['selected']}
        for dispatch in r['dispatches']:
            reason = reasons.get(dispatch['reviewer'].casefold(), 'unknown')
            if reason == 'retained':
                retained.append(dispatch['usd'])
            unknown_reason += reason == 'unknown'
    priced = [usd for usd in retained if usd is not None]
    return dict(runs=len(runs), ordinary_attempt_executions=sum(e['task_kind'] == 'ordinary' for e in attempts),
                fix_attempt_executions=sum(e['task_kind'] == 'final-review-fix' for e in attempts),
                unclassified_attempt_executions=sum(e['task_kind'] is None for e in attempts),
                verify_repair_executions=sum(len(r['stages']['implement-repair']) for r in runs),
                replan_decisions=sum(len(r['replan_decisions']) for r in runs),
                retry_executions=sum(len(r['stages']['retry']) for r in runs),
                operator_retried_runs=sum(r['operator_retried'] is True for r in runs),
                operator_retry_unknown_runs=sum(r['operator_retried'] is None for r in runs),
                fix_tasks=sum(t['fix_round'] is not None for r in runs for t in r['tasks']),
                panel_rounds=len(rounds), panel_dispatches=sum(len(r['dispatches']) for r in rounds),
                panel_dispatches_without_known_reason=unknown_reason, retention_dispatches=len(retained),
                retention_known_usd=sum(priced) if priced else None, retention_unpriced_dispatches=len(retained) - len(priced))


def audit(path, ids):
    if not isinstance(ids, list) or any(type(i) is not int or i <= 0 for i in ids):
        raise ValueError("--runs must be a JSON array of positive integer run IDs")
    runs, excluded = [], []
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("BEGIN")
        for rid in sorted(set(ids)):
            row = db.execute("SELECT id, state, repo, bench_id, base_commit, commit_sha, metrics_recorded FROM runs WHERE id=?", (rid,)).fetchone()
            if row is None or row["bench_id"] is not None or row["repo"] is None:
                excluded.append(dict(id=rid, reason="not found" if row is None else "benchmark" if row["bench_id"] is not None else "no repository"))
            else:
                runs.append(audit_run(db, row))
    return dict(schema_version=1, runs=runs, excluded=excluded, observed_totals=observed_totals(runs))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", type=Path)
    parser.add_argument("--runs", required=True, help="JSON array of explicit run IDs")
    args = parser.parse_args()
    try:
        print(json.dumps(audit(args.database, json.loads(args.runs)), indent=2, allow_nan=False))
    except (ValueError, OSError, sqlite3.Error) as ex:
        parser.exit(2, f"audit: {ex}\n")
