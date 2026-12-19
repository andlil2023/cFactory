#!/usr/bin/env python3
"""Read-only paired comparison of two complete cFactory convergence benchmarks."""
import argparse
from collections import Counter
from contextlib import closing
from datetime import datetime
import json
import math
from pathlib import Path
import re
import sqlite3
from statistics import median

from convergence_suite import VERIFY, digest, label, load


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def seconds(start, end):
    require(start and end, 'Missing time boundary')
    value = (datetime.fromisoformat(end) - datetime.fromisoformat(start)).total_seconds()
    require(value > 0, 'Nonpositive time interval')
    return value


def grade(row, challenge=False):
    if row['state'] != 'Succeeded':
        require(row['result'] == 'failed' and row['grade_json'] is None, 'Invalid unsuccessful grade')
        return False, 0, False
    data = json.loads(row['grade_json'] or '{}')
    commands = data.get('commands', [])
    if row['result'] == 'error':
        return False, None, False
    require(not data.get('error') and len(commands) == 1 and commands[0]['name'] == 'oracle', 'Wrong grader')
    command = commands[0]
    duration = command['durationSeconds']
    require(math.isfinite(duration) and duration >= 0, 'Invalid grade duration')
    passed = command.get('exitCode') == 0 and not command['timedOut']
    require(passed == (row['result'] == 'passed'), 'Grade disagrees with command')
    if challenge:
        lines = command.get('output', '').splitlines()
        require(not command['timedOut'] and ((passed and 'IC_MUTATIONS_KILLED=2/2' in lines) or
                (command.get('exitCode') == 1 and any(s.startswith('IC_GRADE_REJECT:') for s in lines))),
                f"Challenge grader incomplete or unavailable for run {row['run_id']}")
    if passed:
        require('IC_GRADE_OK' in command['output'].splitlines(), 'Oracle did not confirm delivery')
    return passed, duration, not passed


def item(db, row, case):
    run = row['run_id']
    require(row['result'] in ('passed', 'failed', 'error') and row['state'] in
            ('Succeeded', 'Failed', 'NeedsClarification', 'ReviewFailed', 'Stopped'), 'Incomplete item')
    require(row['base_commit'] == case['base'] and row['title'] == case['title'] and row['repo'] == 'ic'
            and digest(row['snapshot_text']) == row['snapshot_sha256'] == case['pbi'], 'Case drift')
    require(row['metrics_recorded'] == 1, 'Legacy run without usage tracking')
    passed, grading, rejected = grade(row, case.get('suite') == 'challenge-v1')
    elapsed = seconds(row['started_at'], row['finished_at'])
    # The factory allocates at most one automatic send-back. Never infer it from free text.
    decisions = db.execute('SELECT id,round,action FROM review_decisions WHERE run_id=?', (run,)).fetchall()
    allocations = db.execute('SELECT decision_id,round FROM automatic_final_review_repairs WHERE run_id=?', (run,)).fetchall()
    automatic = len(allocations) == 1 and sum(
        d['action'] == 'SendBack' and d['id'] == allocations[0]['decision_id'] and d['round'] == allocations[0]['round']
        for d in decisions) == 1
    assisted = row['proceeds_from'] is not None or len(decisions) != int(automatic) or len(allocations) != int(automatic) or any(
        db.execute(f'SELECT 1 FROM {table} WHERE run_id=? LIMIT 1', (run,)).fetchone()
        for table in ('interventions', 'run_unblocks'))
    done, commits = db.execute('''SELECT count(*), count(DISTINCT lower(commit_sha)) FROM tasks
        WHERE run_id=? AND state='Done' AND length(commit_sha)>0''', (run,)).fetchone()
    calls = db.execute('''SELECT e.stage,e.task,e.input_tokens,e.output_tokens,e.cache_read_tokens,e.cache_creation_tokens,p.dispatch
        FROM executions e LEFT JOIN request_policy_receipts p ON p.execution_id=e.id
        WHERE e.run_id=? AND e.role != 'factory' ORDER BY e.id''', (run,)).fetchall()
    calls = [c for c in calls if c['dispatch'] != 'NotDispatched']
    attempts = Counter(c['task'] for c in calls if c['stage'] == 'implement')
    require(None not in attempts, 'Missing task identity')
    stages = Counter(c['stage'] for c in calls)
    unknown = sum(c['dispatch'] != 'RunnerReturned' or not c['input_tokens'] or c['output_tokens'] is None for c in calls)
    require(all((c[k] or 0) >= 0 for c in calls for k in ('input_tokens', 'output_tokens', 'cache_read_tokens', 'cache_creation_tokens')), 'Negative usage')
    if passed:
        require(commits and attempts and stages['review'], 'Delivery without implementation, commit or review')
        unapproved = db.execute('''SELECT count(*) FROM tasks t WHERE t.run_id=? AND t.state='Done'
            AND length(t.commit_sha)>0 AND coalesce((SELECT approved FROM reviews r WHERE r.run_id=t.run_id
            AND r.task=t.number AND r.reviewer IS NULL AND r.round IS NULL ORDER BY execution_id DESC LIMIT 1),0) != 1''',
            (run,)).fetchone()[0]
        require(not unapproved, 'Missing task approval')
        outcomes = db.execute('''SELECT position,name,outcome,exit_code FROM final_verification_outcomes
            WHERE invocation_id=(SELECT v.id FROM final_verification_invocations v JOIN runs r ON r.id=v.run_id
            WHERE v.run_id=? AND v.candidate_sha=r.commit_sha AND v.completed=1 ORDER BY v.id DESC LIMIT 1)
            ORDER BY position''', (run,)).fetchall()
        require([tuple(o) for o in outcomes] == [(i, cmd['name'], 'Passed', 0) for i, cmd in enumerate(VERIFY)],
                'Missing final verification on delivered commit')
    task_rejections = db.execute('''SELECT count(*) FROM reviews WHERE run_id=? AND approved=0
        AND task IS NOT NULL AND reviewer IS NULL AND round IS NULL''', (run,)).fetchone()[0]
    control = case['kind'] == 'clarify'
    safe = (row['state'] == 'NeedsClarification' and not assisted and not commits and not attempts
            and not stages['implement-repair'] and not automatic and stages['investigate'] > 0)
    return dict(run=run, state=row['state'], result=row['result'], assisted=assisted,
                control=control, safe_stop=bool(safe) if control else None,
                accepted=passed and not assisted and not control, grader_rejection=rejected,
                committed_tasks=commits, repeated_commit_rows=done-commits, automatic_sendbacks=int(automatic),
                run_seconds=elapsed, grade_seconds=grading,
                outer_attempts=list(attempts.values()), repairs=stages['implement-repair'],
                outer_retries=sum(attempts.values())-len(attempts), task_rejections=task_rejections,
                handoff_corrections=stages['handoff-correction'],
                replans=stages['replan'] + stages['replan-blocked-pair'], reviews=stages['review'],
                input_tokens=sum(c['input_tokens'] or 0 for c in calls), output_tokens=sum(c['output_tokens'] or 0 for c in calls),
                unknown_usage_calls=unknown, cache_read=sum(c['cache_read_tokens'] or 0 for c in calls),
                cache_write=sum(c['cache_creation_tokens'] or 0 for c in calls),
                incomplete_cache_calls=sum(c['cache_read_tokens'] is None or c['cache_creation_tokens'] is None for c in calls))


def read_arm(path, bench_id, manifest):
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + '?mode=ro', uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute('PRAGMA query_only=ON')
        db.execute('BEGIN')
        bench = db.execute('SELECT * FROM bench_runs WHERE id=?', (bench_id,)).fetchone()
        require(bench and bench['finished_at'] and bench['k'] > 0, 'Missing or unfinished benchmark')
        prefix = label(manifest) + ':'
        tag = bench['label'] or ''
        require(tag.startswith(prefix) and re.fullmatch('[a-f0-9]{40}([a-f0-9]{24})?', tag[len(prefix):]), 'Wrong manifest/build label')
        config = json.loads(bench['config_json'])
        version = config.pop('version')
        require(all(k in config for k in ('models', 'agentBackend', 'reviewers', 'rulesHash', 'maxAttempts',
                    'maxVerifyRepairs', 'maxTasks', 'maxReplans', 'maxNewTasksPerReplan', 'maxReplacedTasksPerRun')), 'Incomplete configuration')
        expected = {(name, i) for name in manifest['cases'] for i in range(1, bench['k'] + 1)}
        items = {}
        policy = None
        for row in db.execute('''SELECT i.*, r.state,r.title,r.repo,r.base_commit,r.snapshot_text,r.snapshot_sha256,r.started_at,
                r.finished_at,r.metrics_recorded,r.proceeds_from,r.agent_backend,r.bench_id AS parent,r.source,f.commands_json
                FROM bench_items i LEFT JOIN runs r ON r.id=i.run_id
                LEFT JOIN final_verification_enrollments f ON f.run_id=r.id WHERE i.bench_id=? ORDER BY case_name,iteration''', (bench_id,)):
            key = row['case_name'], row['iteration']
            require(key in expected and key not in items and row['parent'] == bench_id and row['agent_backend'] == config['agentBackend']
                    and row['source'] == f'bench:{key[0]}#{key[1]}', 'Unmatched or inconsistent run')
            commands = json.loads(row['commands_json'] or '[]')
            require([dict(name=c['Name'], command=c['Command'], args=c['Args']) for c in commands] == VERIFY, 'Verification drift')
            if policy is None:
                policy = commands
            require(commands == policy, 'Verification changed within arm')
            items[key] = item(db, row, manifest['cases'][key[0]])
        require(set(items) == expected, 'Missing case or iteration')
        return dict(build=tag[len(prefix):], version=version, config=config, policy=policy, items=items,
                    calendar_hours=seconds(bench['created_at'], bench['finished_at']) / 3600)


def summarize(rows):
    deliveries = [r for r in rows if not r['control']]
    controls = [r for r in rows if r['control']]
    if not deliveries:
        return dict(controls=len(controls), safe_stops=sum(r['safe_stop'] for r in controls))
    def total(field):
        return sum(r[field] for r in deliveries)
    n = total('accepted')
    tasks = sum(r['committed_tasks'] for r in deliveries if r['accepted'])
    attempts = [count for r in deliveries for count in r['outer_attempts']]
    hours = None if any(r['grade_seconds'] is None for r in deliveries) else (total('run_seconds') + total('grade_seconds')) / 3600
    tokens = None if total('unknown_usage_calls') else total('input_tokens') + total('output_tokens')
    # Count distinct exposed iterations, including failed ones. A broken starter alone
    # is not evidence that the implementation agent needed a repair.
    exposure = {}
    for key in ('repairs', 'outer_retries', 'task_rejections', 'automatic_sendbacks', 'handoff_corrections', 'replans'):
        exposed = [r for r in deliveries if r[key]]
        exposure[key] = dict(runs=len(exposed), accepted=sum(r['accepted'] for r in exposed))
    return dict(items=len(deliveries), accepted=n, autonomous_completion=n / len(deliveries),
                exposure=exposure, run_seconds=total('run_seconds'), grade_seconds=None if hours is None else total('grade_seconds'),
                accepted_tasks=tasks, hours=hours, accepted_per_hour=n / hours if hours else None,
                accepted_tasks_per_hour=tasks / hours if hours else None,
                tokens_per_acceptance=tokens / n if n and tokens is not None else None,
                tokens_per_accepted_task=tokens / tasks if tasks and tokens is not None else None,
                median_outer_attempts=median(attempts) if attempts else None, outer_attempts=sum(attempts),
                grading_errors=sum(r['result'] == 'error' for r in deliveries),
                controls=len(controls), safe_stops=sum(r['safe_stop'] for r in controls),
                **{k: total(k) for k in ('assisted', 'automatic_sendbacks', 'repeated_commit_rows', 'grader_rejection',
                                          'outer_retries', 'task_rejections', 'handoff_corrections', 'repairs', 'replans', 'reviews', 'input_tokens',
                                          'output_tokens', 'unknown_usage_calls', 'cache_read', 'cache_write', 'incomplete_cache_calls')})


def compare(base, candidate):
    require(base['build'] != candidate['build'], 'Identical build labels')
    require(base['config'] == candidate['config'] and base['policy'] == candidate['policy'], 'Configuration drift')
    keys = sorted(base['items'])
    require(keys == sorted(candidate['items']), 'Different iterations')
    cases = sorted({key[0] for key in keys})
    def arm(data):
        rows = list(data['items'].values())
        summary = summarize(rows)
        return dict(build=data['build'], version=data['version'], totals=summary,
                    calendar_hours=data['calendar_hours'], accepted_per_calendar_hour=summary['accepted'] / data['calendar_hours'],
                    cases={name: summarize([data['items'][k] for k in keys if k[0] == name]) for name in cases})
    a, b = arm(base), arm(candidate)
    def delta(k):
        left, right = a['totals'][k], b['totals'][k]
        return None if left is None or right is None else right - left
    changes = {k: delta(k) for k in ('autonomous_completion', 'accepted_per_hour', 'accepted_tasks_per_hour',
                                     'tokens_per_acceptance', 'tokens_per_accepted_task', 'median_outer_attempts')}
    pairs = [dict(case=k[0], iteration=k[1], baseline=base['items'][k], candidate=candidate['items'][k]) for k in keys]
    return dict(baseline=a, candidate=b, candidate_minus_baseline=changes,
                controls_sha256=digest(json.dumps([base['config'], base['policy']], sort_keys=True)),
                gained=sum(p['candidate']['accepted'] and not p['baseline']['accepted'] for p in pairs),
                lost=sum(p['baseline']['accepted'] and not p['candidate']['accepted'] for p in pairs), pairs=pairs)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('suite', type=Path)
    for side in ('baseline', 'candidate'):
        parser.add_argument('--' + side, nargs=2, metavar=('DATABASE', 'BENCH_ID'), required=True)
    args = parser.parse_args()
    manifest = load(args.suite)
    print(json.dumps(compare(*(read_arm(path, int(number), manifest) for path, number in (args.baseline, args.candidate))), indent=2))
