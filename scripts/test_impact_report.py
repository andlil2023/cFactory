#!/usr/bin/env python3
"""Offline pilot cost/evidence report. Read-only SQLite; never launches verification."""
import argparse
from contextlib import closing
from datetime import datetime
import json
from pathlib import Path, PureWindowsPath
import re
import sqlite3


def summarize(events):
    reports = [json.loads(e['text']) for e in events if e['kind'] == 'test-impact-evidence']
    misses = {}
    for event in events:
        if event['kind'] != 'test-impact-confirmed-miss':
            continue
        miss = json.loads(event['text'])
        key = (miss['candidate'], miss['task'], json.dumps(miss['test'], sort_keys=True))
        misses[key] = miss
    selection = sum(r['selectionSeconds'] for r in reports)
    execution = sum(r['executionSeconds'] for r in reports)
    retry = sum(r.get('gapRetrySeconds', 0) for r in reports)
    # A check writes its start event (selection; legacy pilots wrote 'input') before its evidence: a missing evidence means an interrupted check.
    complete = sum(e['kind'] in ('test-impact-selection', 'test-impact-input') for e in events) == len(reports)
    ran, trimmed = {}, {}
    for r in reports:
        for total, key in ((ran, 'ran'), (trimmed, 'trimmed')):
            for tier, count in (r.get(key) or {}).items():
                total[tier] = total.get(tier, 0) + count
    skipped = sum(r.get('skipped', 0) for r in reports)
    final_run = [json.loads(e['text']) for e in events if e['kind'] == 'test-impact-misses']
    return dict(cost_complete=complete, selection_seconds=selection, targeted_execution_seconds=execution,
                selection_gap_retry_overhead_seconds=retry,
                total_seconds=selection + execution + retry if complete else None,
                observed_total_seconds=selection + execution + retry,
                cost_boundary='Selection and execution on ALL attempts plus gap-retry overhead; '
                              'overhead excludes selection/execution, so retries are not counted twice. '
                              'Initial non-test checks, ordinary review retries and the final full suite are outside this total.',
                confirmed_misses=list(misses.values()),
                ran_by_tier=ran, trimmed_by_tier=trimmed, skipped_tests=skipped,
                final_run_misses=dict(selected=sum(len(m.get('selected', [])) for m in final_run),
                                      trimmed=sum(len(m.get('trimmed', [])) for m in final_run),
                                      unselected=sum(len(m.get('unselected', [])) for m in final_run)),
                ac_evidence=[dict(task=r['task'], attempt=r['attempt'], error=r['error'],
                                  criteria=r.get('criteria', []), regressions=r.get('regressions', []),
                                  classes=r.get('classes'), result_rows=r.get('resultRows')) for r in reports])


def historical_seconds(events, names):
    """Only complete, factory-origin command boundaries; prose/test names are not evidence."""
    starts, seen, total = {}, set(), 0.0
    for event in events:
        if event['kind'] != 'system':
            continue
        text, execution = event['text'], event['execution_id']
        for name in names:
            prefix = f'verify {name}: '
            if not text.startswith(prefix):
                continue
            suffix = text[len(prefix):]
            key = (execution, name)
            if re.match(r'^(?:.*[/\\])?dotnet(?:\.exe)? test(?: |$)', suffix, re.IGNORECASE):
                starts[key] = event['at']
            elif re.fullmatch(r'passed in \d+:\d\d', suffix) and key in starts:
                seconds = (datetime.fromisoformat(event['at']) - datetime.fromisoformat(starts.pop(key))).total_seconds()
                if seconds < 0:
                    return None
                total += seconds
                seen.add(key)
            elif suffix.startswith(('failed with', 'timed out')):
                return None  # not a comparable clean task-verification baseline
    executions = {e['execution_id'] for e in events if e['stage'] == 'implement' and e['state'] == 'Succeeded'}
    if not executions or starts or any((e, n) not in seen for e in executions for n in names):
        return None
    return total, len(executions)


def report(path, run_id):
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + '?mode=ro', uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute('PRAGMA query_only=ON')
        db.execute('BEGIN')
        run = db.execute('SELECT * FROM runs WHERE id=?', (run_id,)).fetchone()
        if run is None:
            raise ValueError('Run not found')

        def events(identifier):
            return [dict(row) for row in db.execute('''SELECT o.*, e.stage, e.state FROM output_events o
                JOIN executions e ON e.id=o.execution_id WHERE e.run_id=? ORDER BY o.at, o.execution_id, o.seq''', (identifier,))]

        current = events(run_id)
        result = summarize(current)
        result['run'] = run_id
        result['baseline'] = dict(status='unavailable', reason='No clean earlier run with matching repo and durable full-suite configuration.')
        suite = db.execute('SELECT commands_json FROM final_verification_enrollments WHERE run_id=?', (run_id,)).fetchone()
        if suite:
            commands = [{key[0].lower() + key[1:]: value for key, value in command.items()}
                        for command in json.loads(suite[0])]
            names = [c['name'] for c in commands if PureWindowsPath(c['command']).name.lower() in ('dotnet', 'dotnet.exe') and c['args'][:1] == ['test']]
            candidates = db.execute('''SELECT r.id FROM runs r JOIN final_verification_enrollments f ON f.run_id=r.id
                WHERE r.id<? AND r.repo=? AND r.state='Succeeded' AND f.commands_json=? ORDER BY r.id DESC''',
                                    (run_id, run['repo'], suite[0]))
            for candidate in candidates:
                old = events(candidate[0])
                if any(e['kind'] == 'test-impact-evidence' for e in old) or not names:
                    continue
                baseline = historical_seconds(old, names)
                if baseline is None:
                    continue
                seconds, tasks = baseline
                pilot_tasks = len({r['task'] for r in result['ac_evidence']})
                result['baseline'] = dict(status='available', run=candidate[0],
                    historical_test_seconds=seconds, historical_tasks=tasks,
                    historical_seconds_per_task=seconds / tasks,
                    pilot_seconds_per_task=result['total_seconds'] / pilot_tasks if pilot_tasks and result['cost_complete'] else None,
                    caveat='Same repo and configured suite, not a paired workload experiment. Gap overhead includes repeated non-test checks.')
                break
        return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('database')
    parser.add_argument('run', type=int)
    args = parser.parse_args()
    print(json.dumps(report(args.database, args.run), indent=2))


if __name__ == '__main__':
    main()
