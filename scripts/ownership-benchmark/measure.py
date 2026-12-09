"""Usage: python measure.py BASELINE CANDIDATE OUTPUT.json [--pairs 2].
Requires git, .NET 10 SDK and the fixture packages in the local NuGet cache.
Never starts or connects to a factory host. All builds and worktrees are temporary.
"""
import argparse
import json
import os
import platform
import shutil
import subprocess
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent


def call(*args, cwd, env=None):
    p = subprocess.run([str(x) for x in args], cwd=cwd, env=env, stdout=subprocess.PIPE,
                       stderr=subprocess.STDOUT, encoding='utf-8', errors='replace')
    if p.returncode:
        raise RuntimeError(p.stdout[-8000:])
    return p.stdout.strip()


def put(repo, path, text):
    dest = repo / path
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_text(text, encoding='utf-8')


def seed(repo, sdk):
    repo.mkdir()
    def git(*args): return call('git', *args, cwd=repo)
    git('init', '-q'); git('config', 'user.name', 'Fixture'); git('config', 'user.email', 'fixture@example.invalid')
    git('config', 'commit.gpgsign', 'false'); git('config', 'core.autocrlf', 'false')
    put(repo, '.gitignore', 'bin/\nobj/\n')
    put(repo, 'global.json', json.dumps({'sdk': {'version': sdk, 'rollForward': 'disable'}}))
    put(repo, 'NuGet.Config', '<configuration><packageSources><clear/></packageSources></configuration>')
    put(repo, 'App.slnx', '<Solution>' + ''.join(f'<Project Path="{p}/{p}.csproj"/>' for p in ['Lib','A','B']) + '</Solution>')
    packages = '<ItemGroup>' + ''.join(f'<PackageReference Include="{p}" Version="{v}"/>' for p, v in [
        ('Microsoft.NET.Test.Sdk','17.14.1'), ('xunit','2.9.3'), ('xunit.runner.visualstudio','3.1.4')]) + '</ItemGroup>'
    project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{}</Project>'
    reference = '<ItemGroup><ProjectReference Include="../Lib/Lib.csproj"/></ItemGroup>'
    put(repo, 'Lib/Lib.csproj', project.format('')); put(repo, 'Lib/Product.cs', 'namespace App; public class Product { public static int Value => 0; }\n')
    put(repo, 'A/A.csproj', project.format(packages + reference)); put(repo, 'B/B.csproj', project.format(packages))
    put(repo, 'A/ATests.cs', 'namespace A; public class ATests { [Xunit.Fact] public void ProductIsValid() => Xunit.Assert.True(App.Product.Value >= 0); }')
    put(repo, 'B/BTests.cs', 'namespace B; public class BTests { [Xunit.Fact] public void OtherPasses() {} }')
    git('add','.'); git('commit','-qm','Narrowable'); git('tag','narrowable')
    put(repo, 'B/B.csproj', project.format(packages + reference.replace('<ProjectReference ', '<ProjectReference Condition="\'$(SolutionName)\' == \'App\'" ')))
    git('add','.'); git('commit','-qm','Solution-dependent reference'); git('tag','unsafe')


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('baseline'); cli.add_argument('candidate'); cli.add_argument('output', type=Path)
    cli.add_argument('--pairs', type=int, default=2)
    opt = cli.parse_args()
    if opt.pairs < 1: cli.error('pairs must be positive')
    if opt.output.exists(): cli.error('choose a new output file')
    dotnet = shutil.which('dotnet'); sdk = call(dotnet, '--version', cwd=ROOT)
    refs = {k: call('git', 'rev-parse', '--verify', getattr(opt,k)+'^{commit}', cwd=ROOT) for k in ['baseline','candidate']}
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1', MSBUILDDISABLENODEREUSE='1')
    data = dict(sdk=sdk, os=platform.system()+' '+platform.version(), architecture=platform.machine(), revisions=refs, pairs=opt.pairs, samples=[])
    with tempfile.TemporaryDirectory(prefix='cf-own-') as tmp:
        tmp = Path(tmp); repo = tmp/'fixture'; seed(repo,sdk)
        probes = {}
        for label, rev in refs.items():
            src = tmp/label; probe = tmp/('probe-'+label); probe.mkdir()
            call('git','clone','-q','--no-checkout','--local',ROOT,src,cwd=tmp)
            call('git','checkout','-q','--detach',rev,cwd=src)
            for f in ['Probe.csproj','Program.cs']: shutil.copyfile(HERE/f,probe/f)
            shutil.copyfile(repo/'global.json',probe/'global.json')
            call(dotnet,'build','Probe.csproj','-c','Release','--nologo','-p:FactoryRoot='+str(src),'-nodeReuse:false','-p:UseSharedCompilation=false',cwd=probe,env=env)
            probes[label] = probe/'bin/Release/net10.0/Probe.dll'
        source = call(dotnet,'nuget','locals','global-packages','--list',cwd=repo,env=env).split(': ',1)[1]
        # Offline fixture, identical populated package cache for every fresh worktree.
        template = tmp/'seed-packages'
        call(dotnet,'restore','App.slnx','-s',source,'-p:NuGetAudit=false',cwd=repo,env=dict(env,NUGET_PACKAGES=str(template)))
        for pair in range(opt.pairs):
            for scenario in ['narrowable','unsafe']:
                for label in (['baseline','candidate'] if (pair + (scenario=='unsafe'))%2==0 else ['candidate','baseline']):
                    name = f'{scenario}-{pair+1}-{label}'; cache = tmp/'packages'; shutil.copytree(template,cache)
                    print('Measuring '+name,flush=True)
                    tasks = json.loads(call(dotnet,probes[label],repo,scenario,tmp,name,dotnet,cwd=repo,env=dict(env,NUGET_PACKAGES=str(cache))))
                    for row in tasks:
                        if not row['results'] or any(r['outcome']!='Passed' for r in row['results']): raise RuntimeError(row)
                        if scenario=='unsafe' and len(row['results'])!=2: raise RuntimeError('Unsafe solution scope lost results')
                    data['samples'].append(dict(revision=label, scenario=scenario, pair=pair+1, tasks=tasks))
                    opt.output.write_text(json.dumps(data,indent=2)+'\n',encoding='utf-8')
                    shutil.rmtree(cache)

if __name__ == '__main__': main()
