"""Withheld challenge grader, copied into oracle/ only after a run succeeds."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET


class Reject(Exception):
    pass


def dotnet(work, *args):
    return subprocess.run(['dotnet', *args], cwd=work, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          encoding='utf-8', errors='replace', timeout=120)


def copy(root, work, paths):
    for path in paths:
        src = root / path
        if not src.is_file() or not src.resolve().is_relative_to(root.resolve()):
            raise Reject('missing required file: ' + path)
        (work / path).parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(src, work / path)


def behavior(root, oracle, spec):
    with tempfile.TemporaryDirectory(prefix='ic-behavior-') as name:
        work = Path(name)
        copy(root, work, [*spec['projects'], *spec['production']])
        copy(oracle, work, ['Grade.csproj', 'Program.cs'])
        result = dotnet(work, 'run', '--project', 'Grade.csproj')
        if result.returncode or 'BEHAVIOR_OK' not in result.stdout.splitlines():
            if 'BAD_BEHAVIOR' in result.stdout:
                raise Reject('behavior')
            if 'error CS' in result.stdout:
                raise Reject('production compilation')
            if 'Unhandled exception.' in result.stdout:
                raise Reject('production exception')
            raise RuntimeError('behavior oracle could not execute')


def regression(root, oracle, spec, variant):
    # Only the submitted tests are scored. A missing test, skipped test, crashed runner,
    # compile error or zero discovery must not masquerade as detection of a mutation.
    with tempfile.TemporaryDirectory(prefix='ic-tests-') as name:
        work = Path(name)
        copy(root, work, [*spec['projects'], 'Warehouse.Tests.csproj', 'RegressionTests.cs'])
        copy(oracle / variant, work, spec['production'])
        result = dotnet(work, 'test', 'Warehouse.Tests.csproj', '--results-directory', 'results',
                        '--logger', 'trx;LogFileName=checks.trx')
        trx = work / 'results/checks.trx'
        if not trx.is_file():
            if 'error CS' in result.stdout:
                raise Reject('tests must compile against the public contract')
            raise RuntimeError('missing test report')
        doc = ET.parse(trx)
        rows = doc.findall('./{*}Results/{*}UnitTestResult')
        if not rows or any(r.get('outcome') not in ('Passed', 'Failed') for r in rows):
            raise Reject('missing or incomplete regression tests')
        if len({r.get('testName') for r in rows}) != len(rows):
            raise Reject('ambiguous regression test names')
        failed = {r.get('testName') for r in rows if r.get('outcome') == 'Failed'}
        summary = doc.find('./{*}ResultSummary')
        if result.returncode != int(bool(failed)) or summary is None or summary.get('outcome') != ('Failed' if failed else 'Completed'):
            raise RuntimeError('inconsistent test result')
        return {r.get('testName') for r in rows}, failed


def grade(root, oracle):
    spec = json.loads((oracle / 'spec.json').read_text(encoding='utf-8'))
    if spec['control']:
        raise Reject('control requires clarification')
    for path, digest in spec['fixed'].items():
        file = root / path
        if not file.is_file() or hashlib.sha256(file.read_bytes()).hexdigest() != digest:
            raise Reject('protected file changed: ' + path)
    behavior(root, oracle, spec)
    names, failures = regression(root, oracle, spec, 'reference')
    if failures:
        raise Reject('regression tests reject correct behavior')
    if len(set(spec['mutations'])) != 2 or len(spec['mutations']) != 2:
        raise RuntimeError('challenge requires two independent mutations')
    for variant in spec['mutations']:
        observed, failures = regression(root, oracle, spec, variant)
        if names != observed or not failures:
            raise Reject('regression tests did not distinguish ' + variant)


if __name__ == '__main__':
    try:
        grade(Path.cwd(), Path(__file__).resolve().parent)
    except Reject as error:
        print('IC_GRADE_REJECT:', error)
        raise SystemExit(1)
    except Exception as error:
        print('IC_GRADE_ERROR:', type(error).__name__, str(error)[:160])
        raise SystemExit(2)
    print('IC_MUTATIONS_KILLED=2/2')
    print('IC_GRADE_OK')
