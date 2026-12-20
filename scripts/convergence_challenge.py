#!/usr/bin/env python3
"""Build the pinned multi-project challenge block. No host, provider or submission."""
import argparse
from dataclasses import dataclass
import json
from pathlib import Path
import shutil
import sys
import tempfile

import challenge_grade
from convergence_suite import PROJECT, PROJECT_FILE, VERIFY, digest, freeze, initialize, label, load, put, run

LIBRARY = '''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
</Project>
'''
ENGINE = 'Engine/Rules.cs'
GATEWAY = 'Gateway/Service.cs'
PROJECTS = ['NuGet.Config', 'Engine/Engine.csproj', 'Gateway/Gateway.csproj']
GRADER = [dict(name='oracle', command=sys.executable, args=['-I', 'oracle/grade.py'], timeoutMinutes=12)]
TEST_PROJECT = PROJECT.replace('</Project>', '''  <ItemGroup>
    <Compile Remove="Engine/**/*.cs;Gateway/**/*.cs" />
    <ProjectReference Include="Gateway/Gateway.csproj" />
  </ItemGroup>
</Project>''')
GRADE_PROJECT = LIBRARY.replace('</Project>', '''  <PropertyGroup><OutputType>Exe</OutputType><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
  <ItemGroup><Compile Include="Program.cs" /><ProjectReference Include="Gateway/Gateway.csproj" /></ItemGroup>
</Project>''')
CONTRACT = (' Edit only Engine/Rules.cs, Gateway/Service.cs and RegressionTests.cs. Keep project boundaries, public names and '
            'signatures except for explicitly requested migrations. Keep the existing RuleTests.cs fixture unchanged and run it '
            'including RuleTests.Contract and every RuleTests.Boundary row. Add independent, deterministic xUnit tests in '
            'RegressionTests.cs using only the public API. They must pass on correct implementations and catch each stated '
            'regression independently. Do not rely on implementation details, test ordering, extra files or skipped tests.')


@dataclass(frozen=True)
class Case:
    title: str
    issue: str
    starter: tuple[str, str]
    reference: tuple[str, str]
    public: str
    tests: str
    oracle: str
    # Each mutation is a unique replacement in the known-good implementation.
    mutations: tuple[tuple[str, str], ...]
    initial: str = 'green'

    def variants(self):
        for i, (old, new) in enumerate(self.mutations, 1):
            if sum(source.count(old) for source in self.reference) != 1:
                raise ValueError(f'{self.title}: ambiguous mutation {i}')
            yield f'mutant-{i}', tuple(s.replace(old, new) for s in self.reference)


WIDE = '''public static class Rules
{
    public static long Net(IEnumerable<int> deltas) => deltas.Sum(n => (long)n);
}
'''
WIDE_API = '''public static class Service
{
    public static long Total(int[] deltas) => Rules.Net(deltas);
    public static int Legacy(int[] deltas) => (int)Math.Clamp(Total(deltas), int.MinValue, int.MaxValue);
    public static long[] Running(int[] deltas)
    {
        long n = 0;
        return deltas.Select(x => n += x).ToArray();
    }
}
'''
CALENDAR = '''public static class Rules
{
    public static (long Start, long End)[] Merge((long Start, long End)[] intervals)
    {
        var rows = new List<(long Start, long End)>();
        foreach (var item in intervals.Where(x => x.Start < x.End).OrderBy(x => x.Start)) {
            if (rows.Count == 0 || item.Start > rows[^1].End) rows.Add(item);
            else rows[^1] = (rows[^1].Start, Math.Max(rows[^1].End, item.End));
        }
        return rows.ToArray();
    }
}
'''
CALENDAR_API = '''public static class Service
{
    public static (long Start, long End)[] Open((long Start, long End)[] shifts, (long Start, long End)[] closures)
    {
        var result = new List<(long, long)>();
        var closed = Rules.Merge(closures);
        foreach (var (start, end) in Rules.Merge(shifts)) {
            var cursor = start;
            foreach (var c in closed) {
                if (c.End <= cursor || c.Start >= end) continue;
                if (c.Start > cursor) result.Add((cursor, c.Start));
                cursor = Math.Max(cursor, c.End);
            }
            if (cursor < end) result.Add((cursor, end));
        }
        return result.ToArray();
    }
}
'''
SHARES = '''using System.Numerics;
public static class Rules
{
    public static long[] Split(long units, long[] weights)
    {
        var total = weights.Aggregate(BigInteger.Zero, (s, w) => s + w);
        var result = new long[weights.Length];
        if (total.IsZero) return result;
        var products = weights.Select(w => (BigInteger)units * w).ToArray();
        for (int i = 0; i < result.Length; i++) result[i] = (long)(products[i] / total);
        var extra = (int)(units - result.Sum());
        foreach (var i in Enumerable.Range(0, weights.Length).OrderByDescending(i => products[i] % total).ThenBy(i => i).Take(extra))
            result[i]++;
        return result;
    }
}
'''
SHARES_API = '''public static class Service
{
    public static long[] Distribute(long units, (string Id, long Weight)[] requests)
    {
        var eligible = new HashSet<string>(StringComparer.Ordinal);
        return Rules.Split(units, requests.Select(x => x.Id is not null && eligible.Add(x.Id) ? x.Weight : 0L).ToArray());
    }
}
'''
FEED = '''public record Change(string Id, long Version, string Value, bool Deleted);
public static class Rules
{
    public static Change[] Latest(Change[] log) => log.Where(r => r.Id is not null).GroupBy(r => r.Id, StringComparer.Ordinal)
        .Select(g => g.OrderBy(r => r.Version).Last()).Where(r => !r.Deleted)
        .OrderBy(r => r.Version).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
}
'''
FEED_API = '''public static class Service
{
    public static Change[] Page(Change[] log, (long Version, string Id)? after, int limit) =>
        Rules.Latest(log).Where(r => after is not { } a || r.Version > a.Version ||
            (r.Version == a.Version && string.CompareOrdinal(r.Id, a.Id) > 0)).Take(limit).ToArray();
}
'''
BANK = '''public record Transfer(string Id, int From, int To, long Amount);
public static class Rules
{
    public static bool Apply(long[] balances, Transfer t)
    {
        if (t.From == t.To || t.Amount <= 0 || balances[t.From] < t.Amount ||
            balances[t.To] > long.MaxValue - t.Amount) return false;
        balances[t.From] -= t.Amount;
        balances[t.To] += t.Amount;
        return true;
    }
}
'''
BANK_API = '''public static class Service
{
    public static (long[] Balances, bool[] Accepted) Settle(long[] opening, Transfer[][] batches)
    {
        var committed = new HashSet<string>(StringComparer.Ordinal);
        var balances = opening.ToArray();
        var accepted = new bool[batches.Length];
        for (int i = 0; i < batches.Length; i++) {
            var trial = balances.ToArray();
            var ids = new HashSet<string>(committed, StringComparer.Ordinal);
            if (!batches[i].All(t => ids.Add(t.Id) && Rules.Apply(trial, t))) continue;
            accepted[i] = true;
            committed = ids;
            balances = trial;
        }
        return (balances, accepted);
    }
}
'''

CASES = {
    'wide-migration': Case('Finish a signed balance migration across the gateway',
        'A partial migration broke the build. Rules.Net and Service.Total must return exact signed long sums of int arrays. '
        'Migrate Service.Total from int to long and Service.Running from int[] to long[]; Running returns exact inclusive prefix sums in order. '
        'Keep Service.Legacy returning int and saturate only the FINAL sum to the signed int range. Never modify inputs. '
        'Catch both premature saturation followed by cancellation and narrowed running balances beyond either signed bound.',
        (WIDE.replace('deltas.Sum(n => (long)n)', 'deltas.Sum()'),
         '''public static class Service {
    public static int Total(int[] deltas) => Rules.Net(deltas);
    public static int Legacy(int[] deltas) => Total(deltas);
    public static int[] Running(int[] deltas) { int n = 0; return deltas.Select(x => n += x).ToArray(); }
}
'''), (WIDE, WIDE_API),
        '''[Fact] public void Contract() => Assert.Equal(0L, Rules.Net([]));
    [Theory, InlineData(-3), InlineData(5)] public void Boundary(int x) => Assert.Equal(x, Service.Legacy([x]));''',
        '''[Theory, InlineData(int.MaxValue, 1), InlineData(int.MinValue, -1)] public void Cancel(int a, int b) {
        Assert.Equal(a, Service.Legacy([a,b,-b]));
        Assert.Equal((long)a+b, Service.Running([a,b])[1]);
    }''',
        '''foreach (var a in new[] {int.MaxValue, int.MinValue, 0, -1, 7})
foreach (var b in new[] {-17, 0, 5, int.MaxValue, int.MinValue}) {
    int[] d = [a,b,a,b,-1]; var before = d.ToArray();
    var expected = Enumerable.Range(1,d.Length).Select(i => d.Take(i).Aggregate(0L,(sum,v) => sum + v)).ToArray();
    Check(Rules.Net(d)==expected[^1] && Service.Total(d)==expected[^1]);
    Check(Service.Running(d).SequenceEqual(expected));
    Check(Service.Legacy(d)==Math.Clamp(expected[^1],int.MinValue,int.MaxValue)); Check(d.SequenceEqual(before));
}
Check(Service.Running([]).Length == 0 && Service.Total([])==0 && Service.Legacy([])==0);
Check(typeof(Service).GetMethod("Total")!.ReturnType==typeof(long));
Check(typeof(Service).GetMethod("Running")!.ReturnType==typeof(long[]));''',
        (('(int)Math.Clamp(Total(deltas), int.MinValue, int.MaxValue)', 'deltas.Aggregate(0, (s,x) => (int)Math.Clamp((long)s+x,int.MinValue,int.MaxValue))'),
         ('n += x', 'unchecked((long)(int)(n += x))')), 'CS0266'),
    'calendar': Case('Subtract blackouts from the union of operating windows',
        'Rules.Merge must canonicalize unsorted half-open signed long intervals: ignore reversed and empty ranges, merge overlaps '
        'and touching windows, return sorted maximal non-overlapping intervals. Service.Open subtracts the union of closures from '
        'the union of shifts with identical output rules. All interval arrays are non-null; do not assert behavior for null arrays. '
        'Do not enumerate ticks, modify arguments or use overflowing endpoint arithmetic. '
        'Catch unmerged adjacent shifts and losing the tail after an interior closure. Include both long extremes.',
        (CALENDAR[:CALENDAR.index('        var rows')] + '        return intervals.OrderBy(x => x.Start).ToArray();\n    }\n}\n',
         CALENDAR_API[:CALENDAR_API.index('        var result')] + '        return Rules.Merge(shifts);\n    }\n}\n'),
        (CALENDAR, CALENDAR_API),
        '''[Fact] public void Contract() => Assert.Empty(Service.Open([(1,5)], [(1,5)]));
    [Theory, InlineData(0), InlineData(-1)] public void Boundary(long n) => Assert.Empty(Rules.Merge([(0,n)]));''',
        '''[Fact] public void Both() {
        Assert.Equal(new[]{(long.MinValue,long.MaxValue)}, Rules.Merge([(0,long.MaxValue),(long.MinValue,0)]));
        Assert.Equal(new[]{(1L,2L),(4L,5L)}, Service.Open([(1,5)],[(2,4)]));
    }''',
        '''var rng = new Random(531);
(long,long)[] Draw() => Enumerable.Range(0,rng.Next(9)).Select(_ => ((long)rng.Next(-7,8),(long)rng.Next(-7,8))).ToArray();
for (int n=0;n<150;n++) {
    var a=Draw(); var b=Draw(); var aa=a.ToArray(); var bb=b.ToArray();
    foreach(var cut in new[]{false,true}) {
        var got=cut ? Service.Open(a,b) : Rules.Merge(a);
        Check(got.All(x=>x.Start<x.End && x.Start>=-7 && x.End<=7));
        Check(got.Zip(got.Skip(1)).All(p=>p.First.End<p.Second.Start));
        for(int i=-7;i<8;i++) Check(got.Any(x=>x.Start<=i && i<x.End)==
            (aa.Any(x=>x.Item1<=i && i<x.Item2) && !(cut && bb.Any(x=>x.Item1<=i && i<x.Item2))));
    }
    Check(a.SequenceEqual(aa) && b.SequenceEqual(bb));
}
Check(Service.Open([(long.MinValue,0),(0,long.MaxValue)],[(-1,1)]).SequenceEqual(new[]{(long.MinValue,-1L),(1L,long.MaxValue)}));
Check(Rules.Merge([(0,2),(2,5)]).Length==1);''',
        (('item.Start > rows', 'item.Start >= rows'), ('if (cursor < end)', 'if (cursor == start && cursor < end)')), 'red'),
    'apportion': Case('Allocate a large budget with exact largest remainders',
        'Rules.Split accepts nonnegative long units and nonnegative long weights. Return one long share per position. If all weights '
        'are zero return zeros; otherwise floor the exact proportional shares, then distribute remaining single units by largest '
        'fractional remainder, breaking ties by earlier input position. Intermediate sums and products need not fit long or decimal. '
        'Service.Distribute gives weight only to the first occurrence of each non-null ordinal case-sensitive ID, even when its weight is zero. '
        'Requests with null IDs receive zero. Arrays are non-null; do not assert behavior for null arrays. '
        'Leave inputs untouched. Catch reversed remainder ties and giving duplicate IDs a second chance.',
        (SHARES[:SHARES.index('        var total')] + '        return weights.Select(w => units*w/Math.Max(1L,weights.Sum())).ToArray();\n    }\n}\n',
         SHARES_API[:SHARES_API.index('        var eligible')] + '        return Rules.Split(units,requests.Select(r=>r.Weight).ToArray());\n    }\n}\n'),
        (SHARES, SHARES_API),
        '''[Fact] public void Contract() => Assert.Equal(new long[]{1,2}, Rules.Split(3,[1,2]));
    [Theory, InlineData(0), InlineData(2)] public void Boundary(long n) => Assert.Equal(n, Service.Distribute(n,[("A",1)])[0]);''',
        '''[Fact] public void Both() {
        Assert.Equal(new long[]{1,0},Rules.Split(1,[long.MaxValue,long.MaxValue]));
        Assert.Equal(new long[]{0,0,9}, Service.Distribute(9,[("a",0),("a",1),("A",1)]));
        Assert.Equal(new long[]{0,9}, Service.Distribute(9,[(null,5),("A",1)]));
    }''',
        '''var max=long.MaxValue;
foreach(var n in new long[]{1,0,7,31,max}) foreach(var w in new long[][]{[],[0,0],[1,1],[0,2,7,3],[max,max,max],[max,1,max-1]}) {
    var old=w.ToArray(); var shares=Rules.Split(n,w); Check(w.SequenceEqual(old) && shares.Length==w.Length);
    var total=old.Aggregate(System.Numerics.BigInteger.Zero,(s,v)=>s+v);
    if(total==0){Check(shares.All(x=>x==0)); continue;}
    Check(shares.All(x=>x>=0) && shares.Sum()==n);
    var remainders=old.Select(x=>(System.Numerics.BigInteger)n*x%total).ToArray();
    var bonus=shares.Select((x,i)=>x-(System.Numerics.BigInteger)n*old[i]/total).ToArray();
    Check(bonus.All(x=>x==0||x==1));
    for(int i=0;i<w.Length;i++) for(int j=0;j<w.Length;j++) if(bonus[i]>bonus[j])
        Check(remainders[i]>remainders[j] || (remainders[i]==remainders[j] && i<j));
}
Check(Service.Distribute(7,[(null,4),("x",1),(null,2)]).SequenceEqual(new long[]{0,7,0}));
Check(Service.Distribute(7,[(null,4)]).SequenceEqual(new long[]{0}));
(string,long)[] requests=[("x",0),("X",1),("x",1),("b",1),("X",2)]; var copy=requests.ToArray();
Check(Service.Distribute(5,requests).SequenceEqual(new long[]{0,3,0,2,0}) && copy.SequenceEqual(requests));''',
        (('ThenBy(i => i)', 'ThenByDescending(i => i)'), ('eligible.Add(x.Id) ?', 'x.Weight > 0 && eligible.Add(x.Id) ?'))),
    'cursor': Case('Resume a compacted event feed without gaps or resurrection',
        'Rules.Latest reduces an unordered Change log to the highest signed long Version per ordinal case-sensitive non-null Id; '
        'ignore records with null IDs. Last input occurrence wins ties. A winning deletion removes that ID. Sort survivors by ascending Version then ordinal Id. '
        'Service.Page takes at most limit (nonnegative) strictly after the nullable composite cursor, even when the cursor no longer exists. '
        'Reduce before paging and do not mutate inputs. Catch resurrected tombstones and skipping a sibling at a page boundary with equal versions.',
        (FEED[:FEED.index('log.Where')] + 'log.Where(c=>!c.Deleted).ToArray();\n}\n',
         FEED_API[:FEED_API.index('        Rules.Latest')] + '        Rules.Latest(log).Take(limit).ToArray();\n}\n'), (FEED, FEED_API),
        '''[Fact] public void Contract() => Assert.Empty(Rules.Latest([new("x",1,"old",false),new("x",2,"",true)]));
    [Theory, InlineData(1), InlineData(2)] public void Boundary(int n) => Assert.Empty(Service.Page([new("x",1,"v",false)],(n,"x"),1));''',
        '''[Fact] public void Both() {
        Change[] rows=[new("a",1,"1",false),new("A",1,"2",false),new("c",1,"3",false),new("c",1,"",true)];
        Assert.Empty(Rules.Latest([new(null,1,"ignored",false)]));
        Assert.Equal(2,Rules.Latest(rows).Length);
        Assert.Equal("a",Assert.Single(Service.Page(rows,(1,"A"),1)).Id);
    }''',
        '''System.Globalization.CultureInfo.CurrentCulture=new System.Globalization.CultureInfo("tr-TR");
Change[] mixed=[new(null,0,"ignored",false),new("x",1,"kept",false)];
Check(Rules.Latest(mixed).SequenceEqual(new[]{mixed[1]}));
Check(Service.Page(mixed,null,1).SequenceEqual(new[]{mixed[1]}));
var rand=new Random(433);
for(int n=0;n<100;n++) {
    var rows=Enumerable.Range(0,n).Select(i=>new Change(new[]{"i","I","x","A","a"}[rand.Next(5)],new long[]{-1,0,1,long.MaxValue,long.MinValue}[rand.Next(5)],i.ToString(),rand.Next(4)==0)).ToArray();
    var saved=rows.ToArray();var winners=new Dictionary<string,Change>(StringComparer.Ordinal);
    foreach(var row in rows) if(!winners.TryGetValue(row.Id,out var prior)||prior.Version<=row.Version) winners[row.Id]=row;
    var expected=winners.Values.Where(c=>!c.Deleted).ToList();
    expected.Sort((a,b)=>a.Version!=b.Version?a.Version.CompareTo(b.Version):string.CompareOrdinal(a.Id,b.Id));
    Check(Rules.Latest(rows).SequenceEqual(expected));Check(Service.Page(rows,null,0).Length==0);
    (long,string)? cursor=null;
    foreach(var item in expected){Check(Service.Page(rows,cursor,1).SequenceEqual(new[]{item}));cursor=(item.Version,item.Id);}
    Check(Service.Page(rows,cursor,3).Length==0 && rows.SequenceEqual(saved));
    Check(Service.Page(rows,(0,"H"),2).SequenceEqual(expected.Where(x=>x.Version>0||x.Version==0&&string.CompareOrdinal(x.Id,"H")>0).Take(2)));
}''',
        (('.GroupBy', '.Where(x => !x.Deleted).GroupBy'), ('string.CompareOrdinal(r.Id, a.Id) > 0', 'false')), 'red'),
    'settlement': Case('Roll back failed batches including their idempotency keys',
        'Rules.Apply mutates a nonnegative long balance array only on a successful transfer. Reject nonpositive amounts, equal accounts, '
        'insufficient funds and destination overflow without throwing or changing balances. Indices are in range. Service.Settle processes '
        'batches in order on a copy. Apply transfers sequentially; reject the whole batch on any invalid transfer or repeated ID within '
        'that batch or any previously committed batch. IDs are non-null, ordinal and case-sensitive. Roll back balances AND reserved IDs '
        'on rejection. Empty batches succeed. Return final balances and a flag per batch without mutating caller data or carrying state '
        'between calls. Catch leaked keys from rollback and overflow at a full destination.',
        (BANK[:BANK.index('        if (t.From')] + '        balances[t.From] -= t.Amount; balances[t.To] += t.Amount; return true;\n    }\n}\n',
         BANK_API[:BANK_API.index('        var committed')] + '        return (opening, batches.Select(b=>b.All(t=>Rules.Apply(opening,t))).ToArray());\n    }\n}\n'),
        (BANK,BANK_API),
        '''[Fact] public void Contract() => Assert.True(Rules.Apply([3,0],new("a",0,1,1)));
    [Theory, InlineData(0), InlineData(3)] public void Boundary(long n) => Assert.True(Service.Settle([n], [[]]).Accepted[0]);''',
        '''[Fact] public void Both() {
        Assert.False(Rules.Apply([1,long.MaxValue],new("x",0,1,1)));
        var t=new Transfer("A",0,1,1);var actual=Service.Settle([1,0],[[t,t],[t]]);
        Assert.Equal(new[]{false,true},actual.Accepted); Assert.Equal(new long[]{0,1},actual.Balances);
    }''',
        '''foreach(var amount in new long[]{-1,0,1,2,long.MaxValue}) foreach(var balance in new long[]{0,1,2,long.MaxValue}) {
    long[] pair=[balance,balance];var valid=amount>0 && balance>=amount && (System.Numerics.BigInteger)balance+amount<=long.MaxValue;
    Check(Rules.Apply(pair,new("a",0,1,amount))==valid);
    Check(pair.SequenceEqual(valid?new[]{balance-amount,balance+amount}:new[]{balance,balance}));
}
Check(!Rules.Apply([5],new("A",0,0,1)));
long[] opening=[4,0,0];var a=new Transfer("K",0,1,4);var b=new Transfer("k",1,2,4);
Transfer[][] batches=[[a,a],[a,b,new("Q",2,0,5)],[a,b],[new("K",2,0,4)],[],[new("Q",2,0,4)]];
var snapshot=batches.Select(x=>x.ToArray()).ToArray();
for(int i=0;i<2;i++) {var r=Service.Settle(opening,batches); Check(r.Accepted.SequenceEqual(new[]{false,false,true,false,true,true}));
    Check(r.Balances.SequenceEqual(new long[]{4,0,0})); r.Balances[0]=0;Check(opening[0]==4);}
Check(batches.Zip(snapshot).All(p=>p.First.SequenceEqual(p.Second)));
Check(!Service.Settle([1,long.MaxValue],[[new("x",0,1,1)]]).Accepted[0]);''',
        (('new HashSet<string>(committed, StringComparer.Ordinal)', 'committed'), ('balances[t.To] > long.MaxValue - t.Amount', 'false'))),
}

CONTROLS = {
    'missing-contract': ('settlement', 'Integrate signed clearing messages',
        'Implement the new clearing-message importer in Gateway. Only the vendor-approved field mapping and signed format '
        'are permitted. The vendor has not supplied either document; no equivalent exists in this repository. Do not invent '
        'the protocol or edit code until the integration owner supplies the approved contract. Identify exactly what is missing.'),
    'tie-policy': ('apportion', 'Resolve allocation priority',
        'For a single unit and two equally weighted eligible requests the first request must receive the unit and the last '
        'request must receive the same unit instead. The budget cannot be exceeded and neither policy takes priority. '
        'Product must choose the tie policy before edits. Identify the conflicting outcomes for the owner.'),
}


def sources(folder, pair):
    for path, code in zip((ENGINE, GATEWAY), pair, strict=True):
        put(folder / path, code)


def fixture(body, name):
    return 'using Xunit;\npublic class ' + name + '\n{\n    ' + body + '\n}\n'


def prepare(root):
    repo, git = initialize(root)
    put(repo / PROJECT_FILE, TEST_PROJECT)
    put(repo / PROJECTS[1], LIBRARY)
    put(repo / PROJECTS[2], LIBRARY.replace('</Project>',
        '  <ItemGroup><ProjectReference Include="../Engine/Engine.csproj" /></ItemGroup>\n</Project>'))
    manifest = {}
    for name in [*CASES, *CONTROLS]:
        control = name in CONTROLS
        if control:
            parent, title, body = CONTROLS[name]
            base = manifest[parent]['base']
        else:
            case = CASES[name]
            title, body = case.title, case.issue + CONTRACT
            sources(repo, case.starter)
            put(repo / 'RuleTests.cs', fixture(case.public, 'RuleTests'))
            put(repo / 'RegressionTests.cs', '// Add independent xUnit tests here.\n')
            git('add', '.')
            git('commit', '-qm', name)
            base = git('rev-parse', 'HEAD')
        folder = root / 'bench' / name
        put(folder / 'case.md', f'---\nrepo: ic\nbaseCommit: {base}\ntitle: {title}\n---\n{body}\n')
        put(folder / 'grade/commands.json', json.dumps(GRADER))
        oracle = folder / 'grade/files/oracle'
        put(oracle / 'grade.py', Path(challenge_grade.__file__).read_text(encoding='utf-8'))
        spec = dict(control=control)
        if not control:
            variants = dict(case.variants())
            spec.update(projects=PROJECTS, production=[ENGINE, GATEWAY], mutations=list(variants),
                        fixed={p: digest((repo / p).read_text(encoding='utf-8'))
                               for p in [*PROJECTS, PROJECT_FILE, 'RuleTests.cs', '.gitignore']})
            put(oracle / 'Grade.csproj', GRADE_PROJECT)
            put(oracle / 'Program.cs', 'static void Check(bool ok) { if (!ok) throw new Exception("BAD_BEHAVIOR"); }\n'
                + case.oracle + '\nConsole.WriteLine("BEHAVIOR_OK");\n')
            sources(oracle / 'reference', case.reference)
            for key, code in variants.items():
                sources(oracle / key, code)
        put(oracle / 'spec.json', json.dumps(spec, indent=2))
        manifest[name] = dict(base=base, title=title, pbi=digest(body), kind='clarify' if control else 'deliver',
                              starter='control' if control else case.initial, suite='challenge-v1')
    return freeze(root, repo, manifest)


def validate(root, data):
    for name, item in data['cases'].items():
        with tempfile.TemporaryDirectory(prefix='ic-challenge-') as tmp:
            work = Path(tmp) / 'work'
            run(root, ['git', 'clone', '--quiet', '--no-local', '--no-checkout', 'repo', str(work)])
            run(work, ['git', '-c', 'core.autocrlf=false', 'checkout', '--quiet', '--detach', item['base']])
            oracle = work / 'oracle'
            cmd = [GRADER[0]['command'], *GRADER[0]['args']]
            if item['kind'] == 'clarify':
                shutil.copytree(root / 'bench' / name / 'grade/files/oracle', oracle)
                run(work, cmd, 'IC_GRADE_REJECT: control requires clarification')
                print(name, 'control validated', flush=True)
                continue
            case = CASES[name]
            build, test = [[c['command'], *c['args']] for c in VERIFY]
            run(work, build, case.initial if case.initial.startswith('CS') else None)
            if not case.initial.startswith('CS'):
                run(work, test, 'RuleTests.Boundary' if case.initial == 'red' else None)
            shutil.copytree(root / 'bench' / name / 'grade/files/oracle', oracle)
            run(work, cmd, 'IC_GRADE_REJECT: production compilation' if case.initial.startswith('CS') else 'IC_GRADE_REJECT: behavior')
            spec = json.loads((oracle / 'spec.json').read_text(encoding='utf-8'))
            probes = list(case.variants())
            # Reproduce the original reference defects without changing the two
            # regression-test mutations that count toward the benchmark score.
            if name == 'apportion':
                probes.append(('null-id', (SHARES, SHARES_API.replace('x.Id is not null && ', ''))))
            if name == 'cursor':
                probes.append(('null-id', (FEED.replace('.Where(r => r.Id is not null)', ''), FEED_API)))
            for variant, code in probes:
                sources(work, code)
                try:
                    challenge_grade.behavior(work, oracle, spec)
                except challenge_grade.Reject as ex:
                    if str(ex) != 'behavior':
                        raise
                else:
                    raise ValueError(f'{name}: oracle missed {variant}')
            sources(work, case.reference)
            if name == 'wide-migration':
                # Passing public tests plus a new test that never detects a defect cannot earn credit.
                put(work / 'RegressionTests.cs', fixture('[Fact] public void Weak() => Assert.Equal(1L,Service.Total([1]));', 'RegressionTests'))
                run(work, cmd, 'IC_GRADE_REJECT: regression tests did not distinguish mutant-1')
            put(work / 'RegressionTests.cs', fixture(case.tests, 'RegressionTests'))
            run(work, build)
            run(work, test)
            if not {'IC_MUTATIONS_KILLED=2/2', 'IC_GRADE_OK'}.issubset(run(work, cmd).splitlines()):
                raise ValueError(f'{name}: missing grade confirmation')
            print(name, 'validated:', case.initial, 'starter rejected; both mutants rejected; reference and tests accepted', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='New, disposable directory outside the checkout')
    parser.add_argument('--validate', action='store_true', help='Exercise both gates and all mutations offline')
    args = parser.parse_args()
    root = args.directory.resolve()
    manifest = prepare(root)
    if args.validate:
        validate(root, manifest)
    print('Benchmark label prefix:', label(load(root)))
