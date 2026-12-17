# Verifying Pi worker changes

The .NET solution runs the checkout's worker in `CFactory.Agents.Tests`, not the installed factory. Use the SDK in `global.json`, Node >=22.19.0 and npm on PATH (Windows baseline: Node 24.19.0, npm 11.11.0). Windows needs nested jobs; Linux uses Python 3, procfs and a separate child subreaper per invocation. Other platforms have no containment implementation. No Pi login is needed.

## Prepare once per account, platform and lockfile

From the root of a **trusted checkout** as the user running verification, run this PowerShell preparation with registry access. Review dependency changes before repeating it. Do not fetch packages during factory tests.

```powershell
node --version
npm --version
$cache = if ($env:npm_config_cache) { $env:npm_config_cache } else { Join-Path $env:LOCALAPPDATA 'npm-cache' }
$stage = New-Item -ItemType Directory -Path (Join-Path $env:TEMP "worker-$([guid]::NewGuid())")
try {
    Copy-Item src/CFactory.Agents/pi-worker/package.json, src/CFactory.Agents/pi-worker/package-lock.json -Destination $stage.FullName
    Push-Location $stage.FullName
    try {
        npm ci --ignore-scripts --no-audit --no-fund --cache $cache
        if ($LASTEXITCODE -ne 0) { throw 'Worker cache preparation failed' }
        # Inspect the locked SDK here, before disposal (currently 1.7.0).
        $sdk = 'node_modules/@earendil-works/pi-coding-agent'
        (Get-Content "$sdk/package.json" -Raw | ConvertFrom-Json).version
        Select-String -Path "$sdk/dist/core/sdk.js" -Pattern 'streamSimple|provider_stream_event'
    } finally { Pop-Location }
} finally { Remove-Item -Recurse -Force $stage.FullName }
```

A custom `npm_config_cache` must be an absolute path visible in the verifier's environment too. Linux defaults to `~/.npm`. If npm is not installed next to Node on Windows, set `NPM_CLI_JS` to the absolute path of the trusted `npm/bin/npm-cli.js`. Missing tools, an unsupported Node version or `ENOTCACHED` are failures, not skips. Check the reported cache and repeat trusted preparation under the right identity. A working global Pi installation is not evidence that the cache is ready.

## Run and inspect

```powershell
dotnet test tests/CFactory.Agents.Tests --filter 'FullyQualifiedName~PiWorker' --logger 'console;verbosity=normal'
dotnet test CFactory.slnx --nologo -nodeReuse:false -p:UseSharedCompilation=false
```

The bridge copies registered checkout files into a fresh private directory and runs `npm ci --offline --ignore-scripts --no-audit --no-fund` and `node --test` with a structured reporter. Install and suite each have a two-minute deadline. Only the download cache is reused, not an installed tree. The child environment excludes operator credentials and uses a temporary home. Worker fixtures must continue using synthetic credentials and stub providers; offline npm is not a network sandbox for arbitrary JavaScript. Standalone Node CI remains separate.

For **worker-only changes**, request the unchanged C# fixture in the owning task's `evidence.fixtureFiles`:

```json
["tests/CFactory.Agents.Tests/PiWorkerSuiteTests.cs"]
```

The production selector promotes these methods to Direct. A `.mjs` path alone does not do that. Check the selected task's actual test results before review: `Candidate_Node_case_has_a_named_observed_result` rows include full case names, including provider retries. The two `Windows exclusion:` rows pass only when the corresponding Node skips were actually observed on Windows. The inventory assertion also requires the complete suite and a successful child exit. A selection request alone is not proof of execution.

## Add a required case

Add a uniquely named Node test, register the exact title in `PiWorkerGate.RequiredCases`, and register new source/test files in `WorkerInputs` in `tests/CFactory.Agents.Tests/PiWorkerGate.cs`. Do not add a Windows exclusion for new cases. Keep `PiWorkerGateContractTests` synthetic inventory fixtures in sync. Run both commands above and check the new named row. Missing, duplicate, failed, TODO, unexpectedly skipped or unregistered outcomes must be investigated, not suppressed.
