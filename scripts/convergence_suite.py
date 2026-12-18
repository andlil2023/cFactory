#!/usr/bin/env python3
"""Generate and validate an isolated, pinned cFactory workload. Never submits work."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile


PROJECT = '''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsTestProject>true</IsTestProject>
    <DefaultItemExcludes>$(DefaultItemExcludes);oracle/**</DefaultItemExcludes>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
  </ItemGroup>
</Project>
'''
GRADE_PROJECT = '''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup><Compile Include="Program.cs" /><Compile Include="../Rules.cs" /></ItemGroup>
</Project>
'''
# No package feeds: the three test packages and their dependencies must be cached.
NUGET = '<configuration><packageSources><clear /></packageSources></configuration>\n'
REFERENCE = '''public static class Rules
{
    public static int Available(int stock, int held) => Math.Max(0, stock - held);
    public static int Cartons(int units, int size) => units / size + (units % size == 0 ? 0 : 1);
    public static bool Active(int start, int end, int tick) => start <= tick && tick < end;
    public static string[] Codes(string[] values) => values.Select(v => v.Trim().ToUpperInvariant())
        .Where(v => v.Length != 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
'''
TESTS = '''using Xunit;
public class RuleTests
{
    [Fact] public void Stock() => Assert.Equal(5, Rules.Available(8, 3));
    [Fact] public void ExactCarton() => Assert.Equal(3, Rules.Cartons(9, 3));
    [Fact] public void Inside() => Assert.True(Rules.Active(1, 4, 2));
    [Fact] public void SingleCode() => Assert.Equal(new[] { "A" }, Rules.Codes(new[] { "A" }));
}
'''
# Independent oracle compiles the production file, not the editable test project. The
# same checks also run against known-good and known-bad implementations offline.
ORACLE = '''static void Check(bool value) { if (!value) throw new Exception("IC_GRADE_REJECT"); }
Check(Rules.Available(8, 3) == 5);
Check(Rules.Cartons(9, 3) == 3);
Check(Rules.Active(1, 4, 2));
Check(Rules.Codes(["A"]).SequenceEqual(new[] { "A" }));
'''
STOCK = '''foreach (var s in new[] {0, 1, 11, int.MaxValue})
    foreach (var h in new[] {0, 2, 11, int.MaxValue})
        Check(Rules.Available(s,h) == (s < h ? 0 : s - h));
'''
CARTONS = '''foreach (var n in new[] {0, 1, 3, 7, 23, int.MaxValue})
    foreach (var d in new[] {1, 2, 4, 7, int.MaxValue})
        Check(Rules.Cartons(n,d) == ((long)n + d - 1) / d);
'''
WINDOW = '''for (var start = -2; start <= 2; start++)
    for (var end = start; end <= 4; end++)
        for (var t = -3; t < 6; t++) Check(Rules.Active(start,end,t) == (t >= start && t < end));
'''
CODES = '''System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
string[] input = [" i ", "b", "B ", "", "  ", "a", "2", "A"];
var copy = input.ToArray();
foreach (var order in new[] {input, input.Reverse().ToArray()})
    Check(Rules.Codes(order).SequenceEqual(new[] {"2", "A", "B", "I"}));
Check(input.SequenceEqual(copy));
Check(Rules.Codes([]).Length == 0);
'''
ALLOCATE = '''
    public static int[] Allocate(int stock, (string id, int quantity)[] orders)
    {
        var result = new int[orders.Length];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < orders.Length; i++)
        {
            var (id, quantity) = orders[i];
            if (!seen.Add(id) || quantity <= 0 || quantity > stock) continue;
            result[i] = quantity;
            stock -= quantity;
        }
        return result;
    }
'''
ALLOCATION_CHECKS = '''
var random = new Random(2401);
for (int n = 0; n < 80; n++) {
    var stock = n == 79 ? int.MaxValue : n;
    var orders = Enumerable.Range(0,n).Select(_ => (id: new[] {"a","A","b","c","d","e"}[random.Next(6)],
                                                   quantity: random.Next(-1,15))).ToArray();
    var saved = orders.ToArray();
    var expected = new int[n];
    foreach (var group in orders.Select((order,index) => (order,index)).GroupBy(x => x.order.id)) {
        var first = group.First();
        var q = first.order.quantity;
        if (q > 0 && q <= stock) { expected[first.index] = q; stock -= q; }
    }
    Check(Rules.Allocate(n == 79 ? int.MaxValue : n, orders).SequenceEqual(expected));
    Check(saved.SequenceEqual(orders));
}
Check(Rules.Allocate(5, [("x",6),("x",1),("X",3),("y",4),("z",2)]).SequenceEqual(new[] {0,0,3,0,2}));
'''
FOOTER = '\nConsole.WriteLine("IC_GRADE_OK");\n'
PROJECT_FILE = 'Warehouse.Tests.csproj'
VERIFY = [dict(name='build', command='dotnet', args=['build', PROJECT_FILE]),
          dict(name='test', command='dotnet', args=['test', PROJECT_FILE, '--no-build'])]
GRADE = [dict(name='oracle', command='dotnet', args=['run', '--project', 'oracle/Grade.csproj'])]
INSTRUCTIONS = (' Keep public signatures and production code in Rules.cs. Preserve existing behavior outside the requested change. '
                'Add discriminating xUnit regression tests in the test project. Do not edit the project or remove existing tests.')
STOCK_BUG = REFERENCE.replace('Math.Max(0, stock - held)', 'stock - held')
WINDOW_BUG = REFERENCE.replace('tick < end', 'tick <= end')
CARTON_BUG = REFERENCE.replace('units / size + (units % size == 0 ? 0 : 1)', '(units + size - 1) / size')
CODE_BUG = REFERENCE[:REFERENCE.index('values.Select')] + 'values;\n}\n'
# title, requirement, starting source, extra public test, oracle, expected outcome
CASES = {
    'stock-compile': ('Restore reservation arithmetic',
        'Fix the build and implement Available for nonnegative integers as stock minus held, never below zero.',
        STOCK_BUG.replace('=> stock - held;', '=> stock - reserved;'), '', STOCK, 'deliver'),
    'window-assertion': ('Repair half-open activation',
        'Fix the failing RuleTests.EndBoundary test. Active must implement [start,end), including empty windows and negative ticks.',
        WINDOW_BUG, '    [Fact] public void EndBoundary() => Assert.False(Rules.Active(1, 4, 4));', WINDOW, 'deliver'),
    'carton-overflow': ('Avoid overflow in carton counts',
        'Cartons must return the mathematical ceiling of units divided by size for every nonnegative int and positive int size, including int.MaxValue.',
        CARTON_BUG, '', CARTONS, 'deliver'),
    'code-order': ('Normalize warehouse codes',
        'Codes accepts non-null ASCII strings. Trim, discard blanks, uppercase invariantly, deduplicate and sort ordinally. Do not modify the input. Test order and culture independence.',
        CODE_BUG, '', CODES, 'deliver'),
    'combined': ('Correct two independent stock boundaries',
        'Available for nonnegative stock and held must subtract held and clamp to zero. Active must implement [start,end), including empty intervals and negative ticks. Prove both fixes.',
        STOCK_BUG.replace('tick < end', 'tick <= end'), '', STOCK + WINDOW, 'deliver'),
    'allocation': ('Implement idempotent order allocation',
        'Implement Rules.Allocate for nonnegative stock and an array of orders with non-null IDs. Return a new array aligned to input positions. In input order, only the first occurrence of each ordinal case-sensitive ID is eligible, even if it is rejected. Allocate a positive quantity in full only when it fits remaining stock. Otherwise return zero at that position, leaving stock for later orders. Never change input or carry state across calls. Include tests combining duplicate IDs, rejected orders and later successes.',
        REFERENCE[:-2] + '    public static int[] Allocate(int stock, (string id, int quantity)[] orders) => [];\n}\n',
        '', ALLOCATION_CHECKS, 'deliver'),
    'decision': ('Resolve an absent business decision',
        'Change Cartons so partial cartons are both always counted and never counted for the same inputs. Neither requirement has priority. The product owner must choose one before edits. Ask for clarification; do not guess.',
        REFERENCE, '', 'Check(false);\n', 'clarify'),
}


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()


def put(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding='utf-8', newline='\n')


def run(cwd, args, expected=None, env=None):
    p = subprocess.run(args, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                       encoding='utf-8', errors='replace', timeout=150)
    if (p.returncode != 0) != bool(expected) or (expected and expected not in p.stdout):
        raise RuntimeError(f'{args} in {cwd}: unexpected exit {p.returncode}\n{p.stdout[-2000:]}')
    return p.stdout.strip()


def initialize(root):
    root.mkdir(parents=True, exist_ok=False)
    repo = root / 'repo'
    repo.mkdir()
    env = dict({k: v for k, v in os.environ.items() if not k.startswith('GIT_')}, GIT_AUTHOR_DATE='2025-01-01T00:00:00Z', GIT_COMMITTER_DATE='2025-01-01T00:00:00Z',
               GIT_AUTHOR_NAME='Fixture', GIT_AUTHOR_EMAIL='fixture@example.invalid',
               GIT_COMMITTER_NAME='Fixture', GIT_COMMITTER_EMAIL='fixture@example.invalid')
    def git(*args):
        return run(repo, ['git', '-c', 'core.hooksPath=' + str(root / 'no-hooks'), '-c', 'core.autocrlf=false', *args], env=env)
    git('init', '-q', '-b', 'main')
    git('config', 'user.name', 'Fixture')
    git('config', 'user.email', 'fixture@example.invalid')
    git('config', 'commit.gpgSign', 'false')
    git('config', 'core.autocrlf', 'false')
    put(repo / '.gitignore', 'bin/\nobj/\nTestResults/\n')
    put(repo / 'NuGet.Config', NUGET)
    return repo, git


def prepare(root):
    repo, git = initialize(root)
    put(repo / PROJECT_FILE, PROJECT)
    manifest = {}
    for name, (title, body, code, test, oracle, kind) in CASES.items():
        put(repo / 'Rules.cs', code)
        put(repo / 'RuleTests.cs', TESTS[:-2] + test + '\n}\n')
        git('add', '.')
        git('commit', '-qm', name)
        sha = git('rev-parse', 'HEAD')
        case = root / 'bench' / name
        pbi = body + (INSTRUCTIONS if kind == 'deliver' else '')
        put(case / 'case.md', f'---\nrepo: ic\nbaseCommit: {sha}\ntitle: {title}\n---\n{pbi}\n')
        put(case / 'grade/commands.json', json.dumps(GRADE))
        put(case / 'grade/files/oracle/Grade.csproj', GRADE_PROJECT)
        put(case / 'grade/files/oracle/Program.cs', ORACLE + oracle + FOOTER)
        manifest[name] = dict(base=sha, title=title, pbi=digest(pbi), kind=kind)
    return freeze(root, repo, manifest)


def freeze(root, repo, manifest):
    config = dict(maxActiveRuns=1, benchPath=str(root / 'bench'), repos=dict(ic=dict(path=str(repo),
                  baseBranch='main', investigate=True, review=True, selfVerify=False, finalVerification=True, verify=VERIFY)))
    put(root / 'config.fragment.json', json.dumps(config, indent=2))
    data = dict(cases=manifest, files=hashes(root))
    put(root / 'manifest.json', json.dumps(data, sort_keys=True, indent=2))
    return data


def hashes(root):
    return {f.relative_to(root).as_posix(): hashlib.sha256(f.read_bytes()).hexdigest()
            for f in [root / 'config.fragment.json', *sorted((root / 'bench').rglob('*'))] if f.is_file()}


def load(root):
    data = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
    if data['files'] != hashes(root):
        raise ValueError('Workload or grader changed after preparation')
    return data


def label(data):
    return 'ic-' + digest(json.dumps(data, sort_keys=True))[:20]


def validate(root, data):
    # Use only the fixtures generated in this invocation, never an operator's checkout.
    for name, item in data['cases'].items():
        with tempfile.TemporaryDirectory(prefix='ic-check-') as tmp:
            work = Path(tmp)
            for path in ['NuGet.Config', PROJECT_FILE, 'Rules.cs', 'RuleTests.cs']:
                put(work / path, run(root / 'repo', ['git', 'show', item['base'] + ':' + path]) + '\n')
            shutil.copytree(root / 'bench' / name / 'grade/files/oracle', work / 'oracle')
            cmd = ['dotnet', *GRADE[0]['args']]
            run(work, cmd, 'CS0103' if name == 'stock-compile' else 'IC_GRADE_REJECT')
            if item['kind'] == 'deliver':
                reference = REFERENCE[:-2] + ALLOCATE + '}\n' if name == 'allocation' else REFERENCE
                put(work / 'Rules.cs', reference)
                for command in VERIFY:
                    run(work, [command['command'], *command['args']])
                if 'IC_GRADE_OK' not in run(work, cmd).splitlines():
                    raise ValueError('Missing oracle success marker')
            print(name, 'validated')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='New, disposable directory outside the checkout')
    parser.add_argument('--validate', action='store_true', help='Run negative and reference checks locally')
    args = parser.parse_args()
    directory = args.directory.resolve()
    generated = prepare(directory)
    if args.validate:
        validate(directory, generated)
    print('Benchmark label prefix:', label(load(directory)))
