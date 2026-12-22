#!/usr/bin/env python3
"""Deterministic, offline reliability report. Python 3.11+, standard library only."""
import argparse
from collections import Counter, defaultdict
from contextlib import closing
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import sqlite3

PI_ERROR = "Pi could not complete the OpenAI request. Check provider availability and the Pi setup."
INTERRUPTION = re.compile(r"ECONNRESET|connection reset|connection interrupted", re.I)
PI_RETRY = re.compile(r"OpenAI request failed(?::)?[,]? retry \d+ of \d+ in .+\Z")
VERIFY_END = re.compile(r"verify (.+): (passed in \d+:\d+|failed with exit code -?\d+ after \d+:\d+|timed out after .+ min)\Z")
FINAL_STATES = {"Succeeded", "Failed", "Stopped", "NeedsClarification"}
TABLES = ("runs", "executions", "tasks", "attempt_feedback", "reviews", "replans",
          "output_events", "interventions", "review_decisions", "automatic_final_review_repairs", "run_unblocks")


def utf16_prefix(text, length=500):
    # TaskLoop truncates .NET strings in UTF-16 code units, not Unicode code points.
    # A bisected surrogate is replaced when persisted as UTF-8 by .NET.
    return text.encode("utf-16-le")[:length * 2].decode("utf-16-le", errors="replace")


def figure(label, unit, eligible, observed, numerator, *, total=False):
    return dict(label=label, unit=unit, eligible_population=eligible,
                observed_denominator=observed, unknown_count=eligible - observed,
                numerator=numerator, value=(numerator if total else numerator / observed) if observed else None)


def document(value, expected):
    try:
        result = json.loads(value or "null")
        return result if isinstance(result, expected) else None
    except (ValueError, TypeError):
        return None


def snapshot(path, destination):
    """Use SQLite backup (including WAL), never a raw copy of a live database."""
    target = Path(destination).resolve()
    if target.exists():
        raise ValueError("snapshot destination already exists")
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True)) as source:
        # Exclusive creation prevents a concurrent report from overwriting a snapshot.
        with target.open("xb"):
            pass
        try:
            with closing(sqlite3.connect(target)) as output:
                source.backup(output)
        except BaseException:
            target.unlink(missing_ok=True)
            raise


def load(path):
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA query_only=ON")
        db.execute("BEGIN")  # one consistent view across all tables, even if passed a live DB
        data = {name: [dict(row) for row in db.execute(f'SELECT * FROM "{name}"')]
                for name in TABLES}
        available = db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='panel_repair_assignments'").fetchone()
        data["panel_repair_assignments"] = ([dict(row) for row in db.execute('SELECT * FROM panel_repair_assignments')]
                                              if available else None)
        columns = {row["name"] for row in db.execute('PRAGMA table_info(reviews)')}
        data["panel_review_evidence_available"] = {"reviewer", "round"} <= columns
        return data


def task_label(tasks, task):
    latest = max(t["plan"] for t in tasks)
    current = [t for t in tasks if t["number"] != task["number"] and
               (t["state"] == "Done" or (t["plan"] == latest and t["state"] in {"Pending", "Running", "Blocked"}))]
    current.append(task)
    current.sort(key=lambda t: t["number"])
    return f"Task {current.index(task) + 1} of {len(current)} '{task['title']}'"


def rejection_kind(feedback):
    body = document(feedback["json"], dict) or {}
    if body.get("reason") == "review-rejected":
        return "review exhaustion"
    if body.get("reason") in {"exit-code", "timeout"}:
        return "command failure"
    return None


def terminal_rejection(run, tasks, feedback, replans, executions):
    reason = run.get("failure_reason") or ""
    candidates = []
    for f in feedback:
        kind = rejection_kind(f)
        body = document(f["json"], dict) or {}
        summary = body.get("summary")
        if not kind or not isinstance(summary, str) or not summary:
            continue
        attempt = f["attempt"]
        numbered = f.get("task")
        task = next((t for t in tasks if t["number"] == numbered), None)
        # Never substitute another task's title for a numbered feedback record.
        if numbered is not None and task is None:
            continue
        later = [a for a in feedback if a.get("task") == numbered and a["step"] == f["step"]]
        if max(later, key=lambda a: (a["created_at"], a["id"]))["id"] != f["id"]:
            continue
        labels = [task_label(tasks, task)] if task else [f"Step '{f['step']}'"]
        if task and len(tasks) == 1 and not replans:
            labels.append(f"Step '{f['step']}'")  # singleton TaskLoop retains StepRunner's reason
        if numbered is None:
            # Old unnumbered histories are usable only if the task label is unique.
            labels += list({task_label(tasks, t) for t in tasks
                            if sum(task_label(tasks, a) == task_label(tasks, t) for a in tasks) == 1})
        exact = any(reason in (f"{label} did not succeed after {attempt} attempts: {summary}",
                               f"{label} stopped after attempt {attempt}: {summary}") for label in labels)
        # Identical labels across replans cannot disambiguate a direct task rejection.
        if task and sum(task_label(tasks, t) == labels[0] for t in tasks) != 1:
            exact = False
        unsolvable = False
        for p in replans:
            if p is not max(replans, key=lambda a: a["execution_id"]):
                continue
            if p["solvable"] or (numbered is not None and p["failed_task"] != numbered):
                continue
            failed_task = next((t for t in tasks if t["number"] == p["failed_task"]), None)
            if failed_task is None or reason != (f"{task_label(tasks, failed_task)} failed and cannot be solved by a new plan: "
                                                 + utf16_prefix(p["reason"])):
                continue
            # The persisted replan and its execution identify the numbered task that ended the run.
            x = next((x for x in executions if x["id"] == p["execution_id"]), None)
            if (not x or x.get("task") != failed_task["number"] or x["stage"] != "replan"
                    or x["state"] != "Succeeded" or x["id"] != max(a["id"] for a in executions)):
                continue
            prior = [a for a in feedback if a.get("task") == failed_task["number"] and a["step"] == f["step"] and
                     a["created_at"] <= p["created_at"]]
            if prior and max(prior, key=lambda a: (a["created_at"], a["id"]))["id"] == f["id"]:
                unsolvable = True
        if exact or unsolvable:
            candidates.append(kind)
    return candidates[0] if candidates and len(set(candidates)) == 1 else None


def command_rejection(execution, feedback, events):
    error = execution.get("error") or ""
    # A command named ECONNRESET is not a provider failure, even when it launched.
    for f in feedback:
        body = document(f["json"], dict) or {}
        if (f["attempt"] == execution["attempt"] and f.get("task") == execution.get("task")
                and f["step"] == execution["stage"] and body.get("summary") == error
                and body.get("reason") in {"exit-code", "timeout"}):
            return True
    for event in events:
        match = VERIFY_END.fullmatch(event["text"]) if event["kind"] == "system" else None
        if match:
            name, result = match.groups()
            rejected = re.fullmatch(r"failed with exit code (-?\d+) after \d+:\d+", result)
            timed_out = re.fullmatch(r"timed out after (.+) min", result)
            if rejected and error == f"{name} failed with exit code {rejected[1]}.":
                return True
            if timed_out and error == f"{name} did not finish within {timed_out[1]} minutes.":
                return True
    return False


def execution_incident(x, feedback, events):
    error = x.get("error") or ""
    launch = re.fullmatch(r"verify '(.+)': .+", error)
    if launch and any(o["kind"] == "system" and o["text"].startswith(f"verify {launch[1]}: ")
                      and not VERIFY_END.fullmatch(o["text"]) for o in events):
        return "command failure"
    if command_rejection(x, feedback, events):
        return "command failure"
    if error == "factory restarted":
        return "host restart"
    # Pi stores a generic execution error and the diagnostic in a separate terminal error event.
    if error == PI_ERROR:
        if any(o["kind"] == "error" and o["text"].startswith("OpenAI request failed: ")
               and not PI_RETRY.fullmatch(o["text"]) and INTERRUPTION.search(o["text"]) for o in events):
            return "provider interruption"
        return "unknown"
    # Recognize the direct transport diagnostic, not arbitrary substring matches in tool errors.
    if re.fullmatch(r"(?:OpenAI request failed: )?(?:read ECONNRESET|ECONNRESET|connection reset(?: by peer)?|connection interrupted)(?:[.:](?: .*)?)?", error, re.I):
        return "provider interruption"
    return "unknown"


def verification(executions, events):
    intervals, incomplete, unpaired = [], [], []
    for x in executions:
        pending = {}
        for o in events[x["id"]]:
            if o["kind"] != "system":
                continue
            text = o["text"]
            end = VERIFY_END.fullmatch(text)
            if end:
                name = end[1]
                start = pending.pop(name, None)
                seconds = None
                if start:
                    try:
                        seconds = (datetime.fromisoformat(o["at"]) - datetime.fromisoformat(start["at"])).total_seconds()
                    except (ValueError, TypeError):
                        pass
                if seconds is None or seconds < 0:
                    unpaired.append(dict(execution_id=x["id"], command=name, seq=o["seq"]))
                else:
                    intervals.append(dict(execution_id=x["id"], command=name, start_seq=start["seq"],
                                          end_seq=o["seq"], minutes=seconds / 60))
                continue
            # Ignore the producer's output-truncation notice, not another command start.
            if re.fullmatch(r"verify .+: \d+ more lines not shown", text):
                continue
            start = re.fullmatch(r"verify (.+): .+", text)
            if start:
                name = start[1]
                if name in pending:
                    incomplete.append(dict(execution_id=x["id"], command=name, seq=pending[name]["seq"]))
                pending[name] = o
        incomplete.extend(dict(execution_id=x["id"], command=name, seq=o["seq"]) for name, o in sorted(pending.items()))
    return dict(intervals=intervals, incomplete_starts=incomplete, unpaired_results=unpaired,
                observed_minutes=sum(i["minutes"] for i in intervals) if intervals else None,
                complete=bool(intervals) and not incomplete and not unpaired)


def verification_summary(runs):
    """Sum command intervals only; never add enclosing execution durations."""
    complete = sum(r["verification"]["complete"] for r in runs)
    minutes = [r["verification"]["observed_minutes"] for r in runs
               if r["verification"]["observed_minutes"] is not None]
    return dict(unit="minutes", eligible_population=len(runs), complete_runs=complete,
                unknown_or_incomplete_runs=len(runs) - complete,
                observed_minutes=sum(minutes) if minutes else None,
                incomplete_starts=sum(len(r["verification"]["incomplete_starts"]) for r in runs),
                unpaired_results=sum(len(r["verification"]["unpaired_results"]) for r in runs))


def blockers(reviews, tasks):
    groups = defaultdict(list)
    for task in tasks:
        groups[task["number"]] = []
    for r in reviews:
        if r.get("task") is not None and r.get("round") is None and r.get("reviewer") is None:
            groups[r["task"]].append(r)
    result = []
    for task, history in sorted(groups.items()):
        seen, repeated, unknown, observed = set(), 0, 0, 0
        for r in sorted(history, key=lambda r: (r["created_at"], r["id"])):
            findings = document(r["findings"], list)
            if findings is None:
                unknown += 1
                continue
            current = set()
            for f in findings:
                if not isinstance(f, dict):
                    unknown += 1
                    continue
                severity = f.get("severity")
                if not isinstance(severity, str) or severity.lower() not in {"must", "should"}:
                    unknown += 1
                    continue
                if severity.lower() != "must":
                    continue
                file, rule, criterion = f.get("file"), f.get("rule"), f.get("criterion")
                anchor = rule if isinstance(rule, str) and rule.strip() else criterion
                if not isinstance(file, str) or not file.strip() or not isinstance(anchor, str) or not anchor.strip():
                    unknown += 1
                    continue
                key = (file, "rule" if isinstance(rule, str) and rule.strip() else "criterion", anchor.lower())
                observed += 1
                repeated += key in seen
                current.add(key)
            seen.update(current)  # duplicates within one review are not historical repeats
        result.append(dict(task=task, observed_blocker_findings=observed,
                           repeated_blocker_findings=repeated, unmatchable_observations=unknown,
                           reviews_observed=len(history),
                           repeat_indicator=True if repeated else False if history and not unknown else None))
    return result


def exact_number(value):
    return type(value) is int and 0 < value <= 2_147_483_647


def review_time(row):
    try:
        value = datetime.fromisoformat(row.get("created_at"))
        return value.replace(tzinfo=timezone.utc) if value.tzinfo is None else value
    except (ValueError, TypeError):
        return None


def review_findings(row):
    # Match StoredFinding and its nested Core records under JsonSerializerDefaults.Web:
    # case-insensitive property names, quoted Int32 values, and ignored unknown fields.
    inspection = dict(result="string", inspectedTests="strings", searched="string", missing="string")
    evidence = dict(kind="string", trigger="string", failure="string", inspection=inspection)
    recheck = dict(priorBlockerId="string", trigger="string", failure="string")
    conflict = dict(task="int32", owner="nullable-int32", prerequisite="string", whyBefore="string")
    fields = dict(severity="string", rule="string", file="string", line="nullable-int32", problem="string",
                  fix="string", criterion="string", origin="string", history="string", criterionEvidence=evidence,
                  criterionDemotionReason="string", grounding="string", recheck=recheck, planConflict=conflict,
                  missingExecutionEvidence="bool", repairTest="string")

    def read_fields(value, schema):
        if not isinstance(value, dict):
            raise ValueError("expected a finding object")
        names = {name.lower(): name for name in schema}
        result = {}
        for key, item in value.items():
            name = names.get(key.lower())
            if name is None:
                continue
            expected = schema[name]
            if item is None:
                if expected in ("int32", "bool"):
                    raise ValueError("null non-nullable value")
            elif isinstance(expected, dict):
                item = read_fields(item, expected)
            elif expected == "string":
                if not isinstance(item, str):
                    raise ValueError("expected a string")
            elif expected == "strings":
                if not isinstance(item, list) or any(v is not None and not isinstance(v, str) for v in item):
                    raise ValueError("expected string elements")
            elif expected == "bool":
                if type(item) is not bool:
                    raise ValueError("expected a boolean")
            else:
                if isinstance(item, str) and re.fullmatch(r"[+-]?[0-9]+", item):
                    item = int(item)
                if type(item) is not int or not -2_147_483_648 <= item <= 2_147_483_647:
                    raise ValueError("expected an Int32")
            result[name] = item
        return result

    findings = document(row.get("findings"), list)
    if findings is None:
        return None
    try:
        findings = [read_fields(f, fields) for f in findings]
    except ValueError:
        return None
    if any(not isinstance(f.get("problem"), str) or not f["problem"].strip()
           or not isinstance(f.get("severity"), str) or f["severity"].lower() not in {"must", "should"}
           for f in findings):
        return None
    return findings


def first_repair_cases(run_id, reviews, tasks, executions):
    """One observation per traceable first-review Must; exclusions have no finding index."""
    numbered = {t["number"] for t in tasks if exact_number(t["number"])}
    by_id = {x["id"]: x for x in executions}
    groups, outer, cases = defaultdict(list), defaultdict(list), []
    duplicates = Counter()

    def case(task, reason, first=None, index=None, repair=None, other=None, other_index=None, review_id=None):
        return dict(run_id=run_id, task_number=task, review_id=first["id"] if first else review_id,
                    review_execution_id=first.get("execution_id") if first else None, finding_index=index,
                    disposition=reason, repair_execution_id=repair["id"] if repair else None,
                    next_review_id=other["id"] if other else None,
                    next_review_execution_id=other.get("execution_id") if other else None,
                    next_finding_index=other_index)

    def review_execution(x):
        return x.get("stage") == "review" and x.get("role") == "review"

    for r in sorted(reviews, key=lambda a: a["id"]):
        if r.get("reviewer") is not None or r.get("round") is not None:
            continue
        task = r.get("task")
        duplicates[r.get("execution_id")] += 1
        if exact_number(task) and task in numbered:
            groups[task].append(r)
        elif task is not None or review_execution(by_id.get(r.get("execution_id"), {})):
            cases.append(case(None, "unattributed-review", review_id=r["id"]))
    for x in executions:  # already ordered by execution ID
        if exact_number(x.get("task")) and x["stage"] == "implement":
            outer[x["task"]].append(x)

    def verdict(row, task):
        if row is None:
            return None
        x = by_id.get(row.get("execution_id"), {})
        approved, status = row.get("approved"), row.get("status")
        if (not review_execution(x) or x["state"] != "Succeeded" or not exact_number(x.get("task"))
                or x["task"] != task or not exact_number(x.get("attempt")) or x["attempt"] != row.get("attempt")
                or not exact_number(row.get("attempt")) or type(approved) is not int or approved not in (0, 1)
                or status not in (None, "Pass" if approved else "Fail")):
            return None
        return review_findings(row)

    for task, history in sorted(groups.items()):
        dates = {r["id"]: review_time(r) for r in history}
        dated = [r for r in history if dates[r["id"]] is not None]
        first = min(dated, key=lambda r: dates[r["id"]], default=None)
        findings = verdict(first, task)
        if findings is None:
            cases.append(case(task, "first-review-unavailable"))
            continue
        attempt, execution_id, at = first["attempt"], first["execution_id"], dates[first["id"]]
        if (duplicates[execution_id] != 1 or any(
                dates[r["id"]] == at or (exact_number(r.get("attempt")) and r["attempt"] < attempt)
                or (dates[r["id"]] is None and (not exact_number(r.get("attempt")) or r["attempt"] <= attempt))
                for r in history if r is not first) or any(
                review_execution(x) and exact_number(x.get("task")) and x["task"] == task
                and x["id"] < execution_id and exact_number(x.get("attempt")) and x["attempt"] < attempt for x in executions)):
            cases.append(case(task, "first-review-unavailable"))
            continue
        musts = [(i, f) for i, f in enumerate(findings) if f["severity"].lower() == "must"]
        if bool(first["approved"]) == bool(musts):
            cases.append(case(task, "first-review-unavailable", first=first))
            continue
        if not musts:
            continue
        source = next((x for x in reversed(outer[task]) if x["id"] < execution_id), None)
        passes = [x for x in outer[task] if x["id"] > execution_id][:2]
        repair = passes[0] if passes else None
        other, links = None, defaultdict(list)
        if not source or not exact_number(source.get("attempt")) or source["attempt"] != attempt:
            reason = "missing-source-attempt"
        elif any(review_execution(x) and exact_number(x.get("task")) and x["task"] == task
                 and x["id"] < source["id"] for x in executions):
            reason = "ambiguous-source-attempt"
        elif not repair:
            reason = "missing-repair"
        elif not exact_number(repair.get("attempt")) or repair["attempt"] != attempt + 1:
            reason = "ambiguous-repair"
        elif (repair["state"] in {"Running", "Stopped", "Limited"}
              or (repair["state"] == "Failed" and repair.get("error") == "factory restarted")):
            reason = "interrupted-repair"
        else:
            candidates = [r for r in history if type(r.get("execution_id")) is int and r["execution_id"] > repair["id"]
                          and (len(passes) == 1 or r["execution_id"] < passes[1]["id"])]
            other = candidates[0] if len(candidates) == 1 else None
            current = verdict(other, task)
            if len(candidates) > 1 or (other and duplicates[other["execution_id"]] != 1):
                reason = "ambiguous-repair"
            elif (current is None or other["attempt"] != repair["attempt"] or dates[other["id"]] is None
                  or dates[other["id"]] <= at):
                reason = "unavailable-repair-review"
            else:
                reason = "no-linked-disposition"
                if other["approved"] == 0:
                    for i, f in enumerate(current):
                        link = (f.get("recheck") or {}).get("priorBlockerId")
                        if f["severity"].lower() == "must" and link is not None:
                            links[link].append((i, f))
        for ordinal, (index, _) in enumerate(musts, 1):
            matches = links[f"R{execution_id}-B{ordinal}"]
            disposition, matched_index = reason, None
            if len(matches) > 1:
                disposition = "ambiguous-link"
            elif matches:
                i, f = matches[0]
                if f.get("origin") == "unresolved" and all((f["recheck"].get(k) or "").strip()
                                                          for k in ("trigger", "failure")):
                    disposition, matched_index = "unresolved", i
            cases.append(case(task, disposition, first, index, repair, other, matched_index))
    return cases


def convergence_cases(run_id, reviews, tasks, executions, feedback):
    """Safe contributors for distinct recurrence and outer-candidate populations.

    Tree equality describes tracked candidate contents, never semantic progress. Missing
    review dispatches and non-reservation rejections remain barriers, not missing rows
    that can be skipped to find a more convenient predecessor.
    """
    def scoped(rows):
        return [r for r in rows if r.get("run_id", run_id) == run_id]

    tasks, executions, reviews, feedback = map(scoped, (tasks, executions, reviews, feedback))
    panel_tasks = {t["number"] for t in tasks if exact_number(t.get("number")) and t.get("fix_round") is not None}
    numbered = {t["number"] for t in tasks if exact_number(t.get("number"))} - panel_tasks
    by_id = {x["id"]: x for x in executions}
    ordinary = [r for r in reviews if r.get("round") is None and r.get("reviewer") is None]
    duplicates = Counter(r.get("execution_id") for r in ordinary)
    recurrence, repairs = [], []
    history = defaultdict(lambda: defaultdict(list))

    def review_execution(x):
        return x.get("stage") == "review" and x.get("role") == "review"

    def recurrence_case(row, task, reason, index=None, prior=None, prior_index=None, prior_execution_id=None):
        return dict(run_id=run_id, task_number=task, review_id=row["id"],
                    review_execution_id=row.get("execution_id") if task is not None else None,
                    finding_index=index, prior_review_id=prior["id"] if prior else None,
                    prior_review_execution_id=prior_execution_id,
                    prior_finding_index=prior_index, disposition=reason)

    for row in ordinary:
        task, x = row.get("task"), by_id.get(row.get("execution_id"), {})
        if exact_number(task) and task in panel_tasks:
            continue
        if exact_number(task) and task in numbered:
            history[task][row.get("execution_id", 0)].append(row)
        elif task is not None or review_execution(x):
            recurrence.append(recurrence_case(row, None, "unattributed-review"))
    # Include dispatches without a persisted verdict, including unnumbered verdicts
    # whose execution identifies the task. These barriers have no fabricated review ID.
    for x in executions:
        if review_execution(x) and exact_number(x.get("task")) and x["task"] in numbered:
            history[x["task"]][x["id"]]

    def valid_review(rows, task):
        if len(rows) != 1:
            return None
        row = rows[0]
        x = by_id.get(row.get("execution_id"), {})
        approved, status = row.get("approved"), row.get("status")
        if (duplicates[row.get("execution_id")] != 1 or not review_execution(x)
                or x.get("state") != "Succeeded" or not exact_number(x.get("task")) or x["task"] != task
                or not exact_number(x.get("attempt")) or not exact_number(row.get("attempt"))
                or x["attempt"] != row["attempt"] or type(approved) is not int or approved not in (0, 1)
                or status not in (None, "Pass" if approved else "Fail") or review_time(row) is None):
            return None
        start, end = execution_interval(x)
        # ReviewerStep persists the verdict before StepRunner finishes its execution.
        if start is None or end is None or not start <= review_time(row) <= end:
            return None
        findings = review_findings(row)
        if findings is None or bool(approved) == any(f["severity"].lower() == "must" for f in findings):
            return None
        return findings

    def checklist(row, findings):
        return {f"R{row['execution_id']}-B{ordinal}": index for ordinal, index in enumerate(
            (i for i, f in enumerate(findings) if f["severity"].lower() == "must"), 1)}

    def execution_interval(x):
        return (review_time(dict(created_at=x.get("started_at"))),
                review_time(dict(created_at=x.get("finished_at"))))

    for task, events in sorted(history.items()):
        prior_rows, prior_id = None, None
        for execution_id, rows in sorted(events.items()):
            findings = valid_review(rows, task)
            prior = prior_rows[0] if prior_rows is not None and len(prior_rows) == 1 else None
            if findings is None:
                recurrence.extend(recurrence_case(r, task, "unavailable-review", prior=prior,
                                                   prior_execution_id=prior_id) for r in rows)
            elif prior_rows is not None:
                row = rows[0]
                prior_findings = valid_review(prior_rows, task)
                available = (prior_findings is not None and review_time(prior) < review_time(row)
                             and prior["attempt"] < row["attempt"])
                targets = checklist(prior, prior_findings) if available else {}
                links = Counter((f.get("recheck") or {}).get("priorBlockerId") for f in findings
                                if f["severity"].lower() == "must")
                for index, finding in enumerate(findings):
                    if finding["severity"].lower() != "must":
                        continue
                    link = finding.get("recheck") or {}
                    target = link.get("priorBlockerId")
                    prior_index, reason = None, "unavailable-predecessor" if not available else "no-linked-disposition"
                    if available and target in targets:
                        if links[target] > 1:
                            reason = "ambiguous-link"
                        elif finding.get("origin") == "unresolved" and all(
                                (link.get(k) or "").strip() for k in ("trigger", "failure")):
                            prior_index, reason = targets[target], "linked-recurrence"
                    recurrence.append(recurrence_case(row, task, reason, index, prior, prior_index, prior_id))
            prior_rows, prior_id = rows, execution_id

    def feedback_body(row):
        body = document(row.get("json"), dict)
        if body is None:
            return None
        body = {k.lower(): v for k, v in body.items()}
        # Web JSON permits quoted integer values, but SQL identities remain exact.
        for name, maximum in (("attempt", 2_147_483_647), ("reviewexecutionid", 9_223_372_036_854_775_807)):
            value = body.get(name)
            if isinstance(value, str) and re.fullmatch(r"[+-]?[0-9]+", value):
                value = int(value)
                body[name] = value
            if value is not None and (type(value) is not int or not 1 <= value <= maximum):
                return None
        for name in ("source", "reason", "blockedcandidatetree", "blockedcomparison", "blockedrepairdelta"):
            if body.get(name) is not None and not isinstance(body[name], str):
                return None
        for name in ("blockedids", "unfinishedids"):
            value = body.get(name)
            if value is not None and (not isinstance(value, list) or any(not isinstance(i, str) for i in value)):
                return None
        return body

    bodies = {f["id"]: feedback_body(f) for f in feedback}

    def reservation(row):
        body = bodies[row["id"]] or {}
        return (exact_number(row.get("task")) and exact_number(row.get("attempt"))
                and row["attempt"] == body.get("attempt") and body.get("source") == "task-review-handoff"
                and body.get("reason") == "handoff-correction-requested")

    def terminal(x, source):
        rows = [f for f in feedback if f.get("step") == "implement" and exact_number(f.get("task"))
                and f["task"] == x.get("task") and exact_number(f.get("attempt")) and f["attempt"] == x.get("attempt")
                and not reservation(f)]
        candidates = []
        for f in rows:
            body = bodies[f["id"]] or {}
            if (body.get("source") == "task-review-handoff" and body.get("reason") in ("blocked-handoff", "unfinished-handoff")
                    and body.get("reviewexecutionid") == source["execution_id"]
                    and body.get("attempt") == x["attempt"]):
                candidates.append(f)
        if len(candidates) != 1:
            return None, "unmatched-feedback"
        error = "intervening-rejection" if max(rows, key=lambda f: f["id"])["id"] != candidates[0]["id"] else None
        return candidates[0], error

    def finished(x):
        start, end = execution_interval(x)
        return (x.get("state") == "Failed" and x.get("error") != "factory restarted"
                and start is not None and end is not None and end >= start)

    def complete(body, expected):
        blocked, unfinished = body.get("blockedids") or [], body.get("unfinishedids") or []
        if (any(not i.strip() for i in blocked + unfinished) or len(set(blocked + unfinished)) != len(blocked + unfinished)
                or set(blocked + unfinished) != expected):
            return False
        # BlockedFeedback persists no structured unfinished array in its blocked branch.
        return (bool(blocked) and not unfinished if body["reason"] == "blocked-handoff" else bool(unfinished) and not blocked)

    def consistent(body):
        label, delta = body.get("blockedcomparison"), body.get("blockedrepairdelta")
        has_delta = bool(delta and delta.strip())
        return label in (None, "unavailable", "changed", "unchanged") and (has_delta == (label == "changed"))

    outer = defaultdict(list)
    for x in sorted(executions, key=lambda x: x["id"]):
        if x.get("stage") == "implement" and not (exact_number(x.get("task")) and x["task"] in panel_tasks):
            task = x.get("task") if exact_number(x.get("task")) and x["task"] in numbered else None
            outer[task].append(x)
    for task, passes in sorted(outer.items(), key=lambda item: (item[0] is not None, item[0] or 0)):
        attempts = Counter(x.get("attempt") for x in passes if exact_number(x.get("attempt")))
        events = sorted(history[task].items())

        def source_before(x):
            return next(((execution_id, rows) for execution_id, rows in reversed(events) if execution_id < x["id"]), None)

        for position, x in enumerate(passes):
            source_event = source_before(x)
            source_id, rows = source_event if source_event is not None else (None, None)
            if rows is None and not (exact_number(x.get("attempt")) and x["attempt"] > 1):
                continue
            prior = passes[position - 1] if position else None
            source = rows[0] if rows and len(rows) == 1 else None
            f = pf = None
            findings = valid_review(rows, task) if rows is not None else None
            if rows is None or task is None:
                reason = "missing-source-review"
            elif findings is None or source["approved"] or not checklist(source, findings):
                reason = "unavailable-source-review"
            elif not exact_number(x.get("attempt")) or attempts[x["attempt"]] != 1:
                reason = "ambiguous-attempt"
            elif not finished(x):
                reason = "interrupted-repair"
            elif x["attempt"] <= source["attempt"] or review_time(source) > execution_interval(x)[0]:
                reason = "unavailable-source-review"
            else:
                f, terminal_error = terminal(x, source)
                if terminal_error is not None:
                    reason = terminal_error
                elif prior is None or source_before(prior) != source_event:
                    reason = "missing-prior-repair"
                elif (not exact_number(prior.get("attempt")) or attempts[prior["attempt"]] != 1
                      or x["attempt"] != prior["attempt"] + 1):
                    reason = "ambiguous-attempt"
                elif not finished(prior) or execution_interval(prior)[1] > execution_interval(x)[0]:
                    reason = "interrupted-repair"
                elif prior["attempt"] <= source["attempt"] or review_time(source) > execution_interval(prior)[0]:
                    reason = "unavailable-source-review"
                else:
                    pf, terminal_error = terminal(prior, source)
                    if terminal_error is not None:
                        reason = terminal_error
                    elif f["id"] <= pf["id"] or any(
                            a.get("step") == "implement" and exact_number(a.get("task")) and a["task"] == task
                            and pf["id"] < a["id"] < f["id"] and not reservation(a) for a in feedback):
                        reason = "intervening-rejection"
                    else:
                        body, previous = bodies[f["id"]], bodies[pf["id"]]
                        expected = set(checklist(source, findings))
                        tree, prior_tree = body.get("blockedcandidatetree"), previous.get("blockedcandidatetree")
                        if not complete(body, expected) or not complete(previous, expected):
                            reason = "incomplete-open-set"
                        elif not tree or not tree.strip() or not prior_tree or not prior_tree.strip():
                            reason = "missing-snapshot"
                        elif (not consistent(body) or not consistent(previous)
                              or (body["reason"] == previous["reason"] == "blocked-handoff"
                                  and body.get("blockedcomparison") is None)
                              or (body.get("blockedcomparison") in ("changed", "unavailable") and tree == prior_tree)
                              or (body.get("blockedcomparison") == "unchanged" and tree != prior_tree)):
                            reason = "contradictory-comparison"
                        else:
                            reason = "unchanged-candidate" if tree == prior_tree else "changed-candidate"
            repairs.append(dict(run_id=run_id, task_number=task, execution_id=x["id"],
                                prior_execution_id=prior["id"] if prior else None,
                                source_review_execution_id=source_id,
                                feedback_id=f["id"] if f else None, prior_feedback_id=pf["id"] if pf else None,
                                disposition=reason))
    recurrence.sort(key=lambda c: (c["task_number"] is not None,
                                   c["review_execution_id"] or 0 if c["task_number"] is not None else 0, c["review_id"]))
    repairs.sort(key=lambda c: c["execution_id"])
    return dict(recurrence_cases=recurrence, repair_cases=repairs)


def convergence_summary(runs):
    recurrence = [c for r in runs for c in r["convergence_cases"]["recurrence_cases"]]
    repairs = [c for r in runs for c in r["convergence_cases"]["repair_cases"]]
    unknown = [c for c in recurrence if c["finding_index"] is not None and c["disposition"] != "linked-recurrence"]
    excluded = [c for c in recurrence if c["finding_index"] is None]
    unknown_repairs = [c for c in repairs if c["disposition"] not in ("unchanged-candidate", "changed-candidate")]
    return dict(linked_recurring_findings=sum(c["disposition"] == "linked-recurrence" for c in recurrence),
                unknown_recurrence_findings=len(unknown), excluded_recurrence_reviews=len(excluded),
                repair_attempts=len(repairs), unchanged_candidate_attempts=sum(c["disposition"] == "unchanged-candidate" for c in repairs),
                changed_candidate_attempts=sum(c["disposition"] == "changed-candidate" for c in repairs),
                unknown_repair_attempts=len(unknown_repairs),
                unknown_recurrence_by_reason=dict(sorted(Counter(c["disposition"] for c in unknown).items())),
                excluded_reviews_by_reason=dict(sorted(Counter(c["disposition"] for c in excluded).items())),
                unknown_repairs_by_reason=dict(sorted(Counter(c["disposition"] for c in unknown_repairs).items())))


def panel_trim(text):
    # Match .NET String.Trim; Python additionally strips U+001C through U+001F.
    return text.strip("\t\n\v\f\r \u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005"
                      "\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000")


def panel_evidence_key(text):
    """Port AutomaticFinalReviewRepair.EvidenceKey, not its looser test-edit parser.

    Keys are private comparison material only; never include them in report output.
    """
    if text is None:
        return None
    rules = [panel_trim(panel_trim(line)[14:]) for line in text.split("\n")
             if panel_trim(line).lower().startswith("decision rule:") and panel_trim(panel_trim(line)[14:])]
    if len(rules) != 1:
        return None

    def encode(*values):
        return "".join(f"{len(v.encode('utf-16-le', errors='surrogatepass')) // 2}:{v}" for v in values)

    cases, triggers = [], set()
    trigger = expected = target = boundary = None

    def finish():
        nonlocal trigger, expected, target, boundary
        if any(value is None for value in (trigger, expected, target, boundary)):
            return False
        identity = encode(trigger, target, boundary)
        if identity in triggers:
            return False
        triggers.add(identity)
        cases.append(encode(trigger, expected, target, boundary))
        trigger = expected = target = boundary = None
        return True

    for line in text.replace("\r\n", "\n").split("\n"):
        trimmed = panel_trim(line)
        proof_detail = trimmed.lower().startswith("proof:")
        if proof_detail:
            trimmed = panel_trim(trimmed[6:])
            if not trimmed:
                return None
        fields = [panel_trim(field) for field in trimmed.split(";")]
        for field in fields:
            if field.lower().startswith("proof:"):
                if trigger is None or proof_detail:
                    return None
                field, proof_detail = panel_trim(field[6:]), True
                if not field:
                    return None

            def value(label):
                return panel_trim(field[len(label):]) if field.lower().startswith(label) else None

            if proof_detail and (value("case:") is not None or value("expected:") is not None):
                return None
            current = None if proof_detail else value("case:")
            if current is not None:
                if trigger is not None and not finish():
                    return None
                if not current:
                    return None
                trigger = current
            elif not proof_detail and (current := value("expected:")) is not None:
                if trigger is None or expected is not None or not current:
                    return None
                expected = current
            elif (current := value("proof target:")) is not None:
                if trigger is None or target is not None or not current:
                    return None
                target = current
            elif (current := value("proof boundary:")) is not None:
                if trigger is None or boundary is not None or not current:
                    return None
                boundary = current
            elif field.lower().startswith("proof:"):
                return None
            elif len(fields) > 1 and trigger is not None and not proof_detail:
                return None
    if trigger is not None and not finish():
        return None
    if not cases:
        return None
    cases.sort(key=lambda c: c.encode("utf-16-be", errors="surrogatepass"))
    return encode(*cases)


def panel_consolidation_cases(run_id, reviews, tasks, executions, assignments):
    """Historical recorded co-assignment, never inferred ownership or saved execution."""
    def scoped(rows):
        return [r for r in rows if r.get("run_id", run_id) == run_id]

    def identity(value):
        return type(value) is int and 0 < value <= 9_223_372_036_854_775_807

    def reviewer_identity(value):
        # OrdinalIgnoreCase uses simple invariant uppercase, not expanding casefold.
        # Dotless i and long s do not fold into the ASCII range in .NET.
        def upper(character):
            if character in ("\u0131", "\u017f"):
                return character
            mapped = character.upper()
            if len(mapped) != 1:
                mapped = character.title()  # Greek simple uppercase with iota subscript.
            return mapped if len(mapped) == 1 else character
        return "".join(upper(c) for c in value)

    result = dict(cases=[], assignment_issues=[], assignment_rows=0, distinct_assigned_groups=0,
                  repeated_assignment_rows=0, context_only_assignments=0, invalid_assignments=0,
                  unavailable_panel_runs=int(reviews is None), unavailable_assignment_runs=int(assignments is None))
    reviews, tasks, executions = map(scoped, (reviews or [], tasks, executions))
    by_execution = defaultdict(list)
    for x in executions:
        if identity(x.get("id")):
            by_execution[x["id"]].append(x)
    review_ids = Counter(r.get("id") for r in reviews)
    review_executions = Counter(r.get("execution_id") for r in reviews)
    panel = [r for r in reviews if r.get("reviewer") is not None or r.get("round") is not None]
    reviewer_rounds = Counter((r["round"], reviewer_identity(r["reviewer"])) for r in panel
                              if exact_number(r.get("round")) and isinstance(r.get("reviewer"), str)
                              and panel_trim(r["reviewer"]))
    sources, known_rounds = {}, {}

    def safe_review_id(row):
        value = row.get("id")
        return value if type(value) is int and -9_223_372_036_854_775_808 <= value <= 9_223_372_036_854_775_807 else 0

    def finding_case(row, index, disposition, task=None, group=None):
        return dict(run_id=run_id, round=row.get("round") if exact_number(row.get("round")) else None,
                    review_id=safe_review_id(row), finding_index=index, task_number=task,
                    group_review_id=group[0] if group else None, group_finding_index=group[1] if group else None,
                    disposition=disposition)

    for row in sorted(panel, key=safe_review_id):
        reviewer, round_number, execution_id = row.get("reviewer"), row.get("round"), row.get("execution_id")
        findings = review_findings(row)
        candidates = by_execution.get(execution_id, []) if identity(execution_id) else []
        x = candidates[0] if len(candidates) == 1 else {}
        at = review_time(row)
        start = review_time(dict(created_at=x.get("started_at")))
        end = review_time(dict(created_at=x.get("finished_at")))
        if identity(row.get("id")) and exact_number(round_number):
            known_rounds[row["id"]] = round_number
        valid = (identity(row.get("id")) and review_ids[row["id"]] == 1 and row.get("task") is None
                 and exact_number(round_number) and isinstance(reviewer, str) and bool(panel_trim(reviewer))
                 and reviewer_rounds[(round_number, reviewer_identity(reviewer))] == 1
                 and identity(execution_id) and review_executions[execution_id] == 1
                 and x.get("stage") == f"review:{reviewer}#{round_number}" and x.get("role") == "review"
                 and x.get("task") is None and x.get("state") == "Succeeded"
                 and type(row.get("approved")) is int and row["approved"] in (0, 1)
                 and row.get("status") == ("Pass" if row["approved"] else "Fail")
                 and at is not None and start is not None and end is not None and start <= at <= end
                 and findings is not None
                 and not (row["approved"] and any(f["severity"].lower() == "must" for f in findings)))
        if not valid:
            result["cases"].append(finding_case(row, None, "unavailable-panel-review"))
            continue
        for index, finding in enumerate(findings):
            if finding["severity"].lower() == "must":
                sources[(row["id"], index)] = (row, finding)

    default = "assignment-evidence-unavailable" if assignments is None else "unassigned"
    source_cases = {ref: finding_case(row, ref[1], default) for ref, (row, _) in sources.items()}
    task_rows = defaultdict(list)
    for task in tasks:
        if exact_number(task.get("number")):
            task_rows[task["number"]].append(task)
    canonical = defaultdict(list)

    def issue(row_index, task, reference_index, reason):
        result["assignment_issues"].append(dict(run_id=run_id, row_index=row_index, task_number=task,
                                                reference_index=reference_index, reason=reason))

    for row_index, assignment in enumerate(scoped(assignments or [])):
        result["assignment_rows"] += 1
        number = assignment.get("task_number")
        number = number if exact_number(number) else None
        matching = task_rows.get(number, [])
        reason, reference_index, refs = None, None, set()
        round_number = matching[0].get("fix_round") if len(matching) == 1 else None
        findings = document(assignment.get("findings"), list)
        if number is None or len(matching) != 1:
            reason = "invalid-task"
        elif not exact_number(round_number):
            reason = "invalid-round"
        elif findings is None or any(not isinstance(ref, str) for ref in findings):
            reason = "unavailable-findings"
        else:
            for index, text in enumerate(findings):
                match = re.fullmatch(r"([1-9][0-9]{0,18}):(0|[1-9][0-9]{0,9})", text)
                ref = (int(match[1]), int(match[2])) if match else None
                if ref is None or not identity(ref[0]) or ref[1] > 2_147_483_647:
                    reason = "invalid-reference"
                elif ref in refs:
                    reason = "duplicate-reference"
                elif review_ids[ref[0]] == 1 and ref[0] in known_rounds and known_rounds[ref[0]] != round_number:
                    reason = "wrong-round"
                elif ref not in sources:
                    reason = "unavailable-source"
                if reason is not None:
                    reference_index = index
                    break
                refs.add(ref)
        if reason is not None:
            result["invalid_assignments"] += 1
            issue(row_index, number, reference_index, reason)
        elif not refs:
            result["context_only_assignments"] += 1
        else:
            canonical[(round_number, tuple(sorted(refs)))].append((number, row_index))

    owners = defaultdict(list)
    for group in canonical:
        for ref in group[1]:
            owners[ref].append(group)
    overlaps = {group for groups in owners.values() if len(groups) > 1 for group in groups}
    result["repeated_assignment_rows"] = sum(len(rows) - 1 for rows in canonical.values())
    for group, rows in canonical.items():
        _, refs = group
        if group in overlaps:
            for number, row_index in rows:
                issue(row_index, number, None, "ambiguous-assignment")
            for ref in refs:
                source_cases[ref]["disposition"] = "ambiguous-assignment"
            continue
        result["distinct_assigned_groups"] += 1
        number = min(number for number, _ in rows)
        supported = defaultdict(list)
        for ref in refs:
            source_cases[ref].update(task_number=number, disposition="unstructured-group")
            key = panel_evidence_key(sources[ref][1].get("fix"))
            if key is not None:
                supported[key].append(ref)
        for members in supported.values():
            reviewers = {reviewer_identity(sources[ref][0]["reviewer"]) for ref in members}
            partitions = [members] if len(reviewers) >= 2 else [[ref] for ref in members]
            for part in partitions:
                representative = min(part)
                for ref in part:
                    source_cases[ref].update(disposition="consolidated" if len(part) > 1 else "supported-singleton",
                                             group_review_id=representative[0], group_finding_index=representative[1])
    result["cases"].extend(source_cases.values())
    result["cases"].sort(key=lambda c: (c["round"] or 0, c["review_id"],
                                       -1 if c["finding_index"] is None else c["finding_index"]))
    result["assignment_issues"].sort(key=lambda i: (i["row_index"], -1 if i["reference_index"] is None else i["reference_index"]))
    return result


def panel_consolidation_summary(runs):
    projections = [r["panel_consolidation_cases"] for r in runs]
    cases = [c for p in projections for c in p["cases"]]
    sources = [c for c in cases if c["finding_index"] is not None]
    excluded = [c for c in cases if c["finding_index"] is None]
    supported = [c for c in sources if c["disposition"] in ("consolidated", "supported-singleton")]
    consolidated = [c for c in supported if c["disposition"] == "consolidated"]
    groups = {(c["run_id"], c["round"], c["group_review_id"], c["group_finding_index"]) for c in supported}
    consolidated_groups = {(c["run_id"], c["round"], c["group_review_id"], c["group_finding_index"]) for c in consolidated}
    unknown_mapping = [c for c in sources if c["task_number"] is None]
    unknown_grouping = [c for c in sources if c["disposition"] not in ("consolidated", "supported-singleton")]
    reduction = len(supported) - len(groups)
    totals = {field: sum(p[field] for p in projections) for field in (
        "assignment_rows", "distinct_assigned_groups", "repeated_assignment_rows", "context_only_assignments",
        "invalid_assignments", "unavailable_panel_runs", "unavailable_assignment_runs")}
    return dict(totals, source_findings=len(sources), mapped_source_findings=len(sources) - len(unknown_mapping),
                supported_source_findings=len(supported), supported_groups=len(groups),
                consolidated_groups=len(consolidated_groups), consolidated_source_findings=len(consolidated),
                unknown_mapping_findings=len(unknown_mapping), excluded_panel_reviews=len(excluded),
                source_reduction=reduction, consolidation_rate=reduction / len(supported) if supported else None,
                unknown_grouping_findings=len(unknown_grouping),
                unknown_mapping_by_reason=dict(sorted(Counter(c["disposition"] for c in unknown_mapping).items())),
                unknown_grouping_by_reason=dict(sorted(Counter(c["disposition"] for c in unknown_grouping).items())),
                excluded_reviews_by_reason=dict(sorted(Counter(c["disposition"] for c in excluded).items())))


def compare(run, inputs, kind):
    row = next((o for o in inputs if o["run_id"] == run["id"] and o["kind"] == kind), None)
    if row is None:
        return dict(kind=kind, observed=False, regression=None, reason="missing observations")
    required_scope = "narrow" if kind == "full-suite" else "local"
    valid = (row.get("comparable") is True and row.get("baseline_scope") == required_scope
             and row.get("target_scope") == ("full" if kind == "full-suite" else "ci")
             and bool(run.get("commit_sha")) and row.get("baseline_revision") == run["commit_sha"]
             and row.get("target_revision") == run["commit_sha"]
             and row.get("baseline_result") in ("passed", "failed") and row.get("target_result") in ("passed", "failed")
             and all(isinstance(row.get(k), str) and row[k].strip() for k in ("baseline_evidence", "target_evidence")))
    return dict(kind=kind, observed=bool(valid), regression=(row["baseline_result"] == "passed" and row["target_result"] == "failed") if valid else None,
                reason="revision-matched comparable evidence" if valid else "incomplete, incomparable or revision-mismatched evidence",
                input=row)


def build_report(data, run_ids, observations=()):
    if any(type(n) is not int or n <= 0 for n in run_ids):
        raise ValueError("run IDs must be positive integers")
    keys = set()
    for o in observations:
        if not isinstance(o, dict) or type(o.get("run_id")) is not int or o.get("kind") not in ("full-suite", "ci"):
            raise ValueError("each observation needs integer run_id and kind full-suite or ci")
        key = (o["run_id"], o["kind"])
        if key in keys:
            raise ValueError("only one observation pair per run and comparison is allowed")
        keys.add(key)
    by_run = {}
    for table in TABLES:
        groups = defaultdict(list)
        for row in data[table]:
            if "run_id" in row:
                groups[row["run_id"]].append(row)
        by_run[table] = groups
    all_runs = {r["id"]: r for r in data["runs"]}
    events = defaultdict(list)
    for o in sorted(data["output_events"], key=lambda o: (o["execution_id"], o["seq"])):
        events[o["execution_id"]].append(o)
    selection, runs = [], []
    for rid in sorted(set(run_ids)):
        r = all_runs.get(rid)
        disposition = ("not found" if r is None else "benchmark" if r.get("bench_id") is not None
                       else "no repository" if r.get("repo") is None else "unfinished state" if r["state"] not in FINAL_STATES
                       else "missing finished_at" if r.get("finished_at") is None else "included")
        selection.append(dict(id=rid, disposition=disposition))
        if disposition != "included":
            continue
        x = sorted(by_run["executions"][rid], key=lambda a: a["id"])
        feedback = sorted(by_run["attempt_feedback"][rid], key=lambda a: a["id"])
        tasks = by_run["tasks"][rid]
        retry = any(i["kind"] == "retry" for i in by_run["interventions"][rid]) or any(
            a["stage"] == "retry" and a["role"] == "factory" and a["state"] == "Succeeded" for a in x)
        auto = {a["decision_id"] for a in by_run["automatic_final_review_repairs"][rid]}
        intervened = (retry or bool(by_run["interventions"][rid]) or bool(by_run["run_unblocks"][rid])
                      or any(d["action"] == "Accept" or (d["action"] == "SendBack" and d["id"] not in auto)
                             for d in by_run["review_decisions"][rid]) or r.get("proceeds_from") is not None
                      or any(p.get("proceeds_from") == rid for p in data["runs"]))
        failed = r["state"] == "Failed"
        decided = r["state"] in {"Succeeded", "Failed"}
        history_known = r.get("metrics_recorded") == 1
        no_retry = False if failed or retry else True if decided and history_known else None
        no_intervention = False if failed or intervened else True if decided and history_known else None
        incidents = [dict(execution_id=a["id"], kind=execution_incident(a, feedback, events[a["id"]]))
                     for a in x if a["state"] == "Failed"]
        terminal = None
        if failed:
            terminal = "host restart" if r.get("failure_reason") == "factory restarted" else None
            if terminal is None:
                # Only a matching terminal execution may supply a transport/launch cause.
                latest = x[-1] if x else None
                if latest and latest["state"] == "Failed" and r.get("failure_reason") in {
                        latest.get("error"), f"Step '{latest['stage']}' failed: {latest.get('error')}"}:
                    terminal = next(i["kind"] for i in incidents if i["execution_id"] == latest["id"])
                    if terminal == "unknown":
                        terminal = None
            terminal = terminal or terminal_rejection(r, tasks, feedback, by_run["replans"][rid], x) or "unknown"
        retry_output = [dict(execution_id=a["id"], seq=o["seq"], text=o["text"]) for a in x for o in events[a["id"]]
                        if o["kind"] == "error" and PI_RETRY.fullmatch(o["text"])]
        # Separate retained retry-description evidence from restart-marked executions: never add the two.
        retained_restart = retry and any(re.search(r"\n\nAn earlier try of this task ended: factory restarted\.(?:\n|$)", t["description"]) for t in tasks)
        agent = [a for a in x if a["role"] != "factory"]
        priced = [a["cost_usd"] for a in agent if a.get("cost_usd") is not None]
        cost = dict(known_usd=sum(priced) if priced else None, complete=bool(agent) and len(priced) == len(agent),
                    priced_executions=len(priced), unknown_executions=len(agent) - len(priced))
        runs.append(dict(id=rid, state=r["state"], terminal_cause=terminal, operator_retried=retry,
                         completion_without_retry=no_retry, completion_without_intervention=no_intervention,
                         feedback_events=[dict(id=f["id"], task=f.get("task"), attempt=f["attempt"],
                                               kind=rejection_kind(f) or "other") for f in feedback],
                         failed_executions=incidents, pi_retry_output=retry_output,
                         retained_restart_after_retry=bool(retained_restart), task_blockers=blockers(by_run["reviews"][rid], tasks),
                         first_repair_cases=first_repair_cases(rid, by_run["reviews"][rid], tasks, x),
                         convergence_cases=convergence_cases(rid, by_run["reviews"][rid], tasks, x, feedback),
                         panel_consolidation_cases=panel_consolidation_cases(
                             rid, by_run["reviews"][rid] if data.get("panel_review_evidence_available", True) else None,
                             tasks, x, data.get("panel_repair_assignments")),
                         verification=verification(x, events), cost=cost,
                         comparisons=[compare(r, observations, k) for k in ("full-suite", "ci")]))
    figures = []
    decided = [r for r in runs if r["state"] in {"Succeeded", "Failed"}]
    for label, state, population in (("succeeded", "Succeeded", decided), ("failed", "Failed", decided),
                                     ("stopped", "Stopped", runs), ("needs clarification", "NeedsClarification", runs)):
        figures.append(figure(label, "runs", len(population), len(population), sum(r["state"] == state for r in population)))
    for label, field in (("completion without operator retry", "completion_without_retry"),
                         ("completion without intervention", "completion_without_intervention")):
        known = [r for r in decided if r[field] is not None]
        figures.append(figure(label, "runs", len(decided), len(known), sum(r[field] for r in known)))
    failed_runs = [r for r in runs if r["state"] == "Failed"]
    causes = Counter(r["terminal_cause"] for r in failed_runs)
    for cause in ("review exhaustion", "command failure", "provider interruption", "host restart", "unknown"):
        figures.append(figure("terminal " + cause, "failed runs", len(failed_runs), len(failed_runs), causes[cause]))
    for kind in ("full-suite", "ci"):
        known = [c for r in runs for c in r["comparisons"] if c["kind"] == kind and c["observed"]]
        figures.append(figure(kind + "-only regression", "runs", len(runs), len(known), sum(c["regression"] for c in known)))
    logical_tasks = [t for r in runs for t in r["task_blockers"]]
    known_tasks = [t for t in logical_tasks if t["repeat_indicator"] is not None]
    figures.append(figure("task with repeated blocking findings", "logical tasks", len(logical_tasks), len(known_tasks),
                          sum(t["repeat_indicator"] for t in known_tasks)))
    repair_cases = [c for r in runs for c in r["first_repair_cases"]]
    first_blockers = sum(c["finding_index"] is not None for c in repair_cases)
    unresolved = sum(c["disposition"] == "unresolved" for c in repair_cases)
    figures.append(dict(figure("first-repair resolution", "first-review blockers", first_blockers, unresolved, 0),
                        unresolved_count=unresolved, excluded_histories_by_reason=dict(Counter(
                            c["disposition"] for c in repair_cases if c["finding_index"] is None)),
                        unknown_findings_by_reason=dict(Counter(c["disposition"] for c in repair_cases
                            if c["finding_index"] is not None and c["disposition"] != "unresolved"))))
    cost_complete = [r for r in failed_runs if r["cost"]["complete"]]
    charges = [r["cost"]["known_usd"] for r in failed_runs if r["cost"]["known_usd"] is not None]
    return dict(schema_version=1, selection=selection, runs=runs, figures=figures,
                convergence=convergence_summary(runs), panel_consolidation=panel_consolidation_summary(runs),
                totals=dict(feedback_events=sum(len(r["feedback_events"]) for r in runs),
                            feedback_by_kind=dict(sorted(Counter(f["kind"] for r in runs for f in r["feedback_events"]).items())),
                            failed_executions=sum(len(r["failed_executions"]) for r in runs),
                            failed_executions_by_kind=dict(sorted(Counter(i["kind"] for r in runs for i in r["failed_executions"]).items())),
                            pi_retry_output_events=sum(len(r["pi_retry_output"]) for r in runs),
                            runs_with_retained_restart_after_retry=sum(r["retained_restart_after_retry"] for r in runs)),
                verification=verification_summary(runs),
                failed_run_verification=verification_summary(failed_runs),
                failed_run_cost=dict(unit="USD", eligible_population=len(failed_runs), complete_runs=len(cost_complete),
                                     unknown_or_incomplete_runs=len(failed_runs) - len(cost_complete),
                                     known_usd=sum(charges) if charges else None,
                                     complete_run_usd=sum(r["cost"]["known_usd"] for r in cost_complete) if cost_complete else None))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", type=Path)
    parser.add_argument("--snapshot", type=Path, help="write a new consistent SQLite snapshot and exit")
    parser.add_argument("--runs", help="JSON array of explicit run IDs, e.g. '[1,2,3]'")
    parser.add_argument("--observations", type=Path, help="optional JSON array of revision-matched check pairs")
    args = parser.parse_args()
    try:
        if args.snapshot:
            snapshot(args.database, args.snapshot)
            return
        ids = json.loads(args.runs) if args.runs is not None else None
        if not isinstance(ids, list):
            raise ValueError("--runs must be a JSON array (use [] for an empty cohort)")
        observations = json.loads(args.observations.read_text(encoding="utf-8")) if args.observations else []
        if not isinstance(observations, list):
            raise ValueError("observations must be a JSON array")
        print(json.dumps(build_report(load(args.database), ids, observations), indent=2, ensure_ascii=True, allow_nan=False))
    except (ValueError, OSError, sqlite3.Error) as ex:
        parser.exit(2, f"report: {ex}\n")


if __name__ == "__main__":
    main()
