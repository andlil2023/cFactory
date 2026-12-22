"""Summarize the existing Host VSTest run, without publishing test output or arguments."""

import argparse
import csv
from collections import defaultdict
from datetime import datetime
import xml.etree.ElementTree as ET


def timings(trx):
    root = ET.parse(trx).getroot()
    start = datetime.fromisoformat(root.find('{*}Times').attrib['start'])
    methods = {unit.attrib['id']: unit.find('{*}TestMethod').attrib
               for unit in root.findall('./{*}TestDefinitions/{*}UnitTest')}
    for result in root.findall('./{*}Results/{*}UnitTestResult'):
        a = result.attrib
        if a['outcome'] == 'NotExecuted' or 'duration' not in a:
            continue
        method = methods[a['testId']]
        h, m, s = map(float, a['duration'].split(':'))
        begin, end = ((datetime.fromisoformat(a[k]) - start).total_seconds()
                      for k in ('startTime', 'endTime'))
        yield (method['className'], method['name'], a['testId'], a['outcome'], begin, end, h * 3600 + m * 60 + s)


def report(rows):
    classes, methods = defaultdict(list), defaultdict(list)
    for cls, method, _, _, begin, end, duration in rows:
        classes[cls].append((begin, end, duration))
        methods[(cls, method)].append(duration)
    print('### Host test timings\n\nLast classes to finish (seconds from TRX run start):\n')
    print('| Class | Cases | First start | Last finish | Summed case seconds |\n|---|---:|---:|---:|---:|')
    for cls, group in sorted(classes.items(), key=lambda item: -max(r[1] for r in item[1]))[:10]:
        print(f'| `{cls.rsplit(".", 1)[-1]}` | {len(group)} | {min(r[0] for r in group):.1f} | '
              f'{max(r[1] for r in group):.1f} | {sum(r[2] for r in group):.1f} |')
    print('\nMost expensive methods (parallel cases can overlap; sums are not wall time):\n')
    print('| Class.Method | Cases | Summed case seconds |\n|---|---:|---:|')
    for (cls, method), durations in sorted(methods.items(), key=lambda item: -sum(item[1]))[:10]:
        print(f'| `{cls.rsplit(".", 1)[-1]}.{method}` | {len(durations)} | {sum(durations):.1f} |')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('trx')
    parser.add_argument('--csv', required=True)
    args = parser.parse_args()
    rows = list(timings(args.trx))
    if not rows:
        parser.error('no executed test timings in the TRX')
    with open(args.csv, 'w', encoding='utf-8', newline='') as f:
        writer = csv.writer(f)
        writer.writerow(('class', 'method', 'case_id', 'outcome', 'start_s', 'finish_s', 'duration_s'))
        writer.writerows(rows)
    report(rows)
