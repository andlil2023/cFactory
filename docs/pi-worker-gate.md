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

## OAuth and inactivity evidence

The pinned Pi 1.7.0 worker uses the `openai` OAuth credential and an `openai-responses` model in the new session tests. With synthetic stored credentials and intercepted `fetch`, the SDK sends the access token as a bearer token to `https://api.openai.com/v1/responses`, not a demonstrated Codex route. The synthetic SSE response produces assistant text and activity progress; `response.created` alone produces progress before any text delta. The successful scenario observes exactly one fetch dispatch. A separate outstanding-fetch scenario observes one dispatch, session abort reaching its fetch signal, and an assistant stop reason of `aborted`.

A separate test composes the standalone inactivity experiment with the SDK session at `streamSimple`; this wiring is **test-only**, not worker activation. With a fake clock and intercepted fetch it observes one dispatch per scenario, pre-response and midstream timeout aborts, a `response.created` deadline reset, external cancellation, and disposal fencing the timer before a subsequent session abort. These are synthetic transports: they do not prove actual network delivery, provider behavior, server-side cancellation, real-time scheduling, production timeout/recovery, or behavior under real credentials. They do not establish inactivity support for Codex, local OpenAI-compatible completions or other provider/API modes. Existing local activity tests are not proof of their timeout semantics.

The cross-process gate also runs the real `PiAgentRunner` and worker stdin/stdout quick-check bridge with a synthetic Responses provider. A test-only preload and a staged-copy-only session hook compose the standalone watchdog at the SDK boundary; neither is installed or activated in production. The callback runs the real `PiQuickChecks` implementation with a test workspace provider and a controlled command runner. While that runner holds the quick-check command active, the fake clock advances beyond the deadline and stale callbacks run: the test observes an armed then completed request, zero outstanding watchdog timers and no abort while held, before releasing the command and verifying the real quick-check diagnostic reaches the next synthetic provider request. No verification subprocess or authoritative factory verification is run. This demonstrates the test composition across the bridge, not production timeout behavior or real-time scheduling.

A scheduler-to-worker test drives a synthetic usage limit through the real `PiAgentRunner` to a Paused run, observes the first worker's timer cleanup and exit, then resumes with an independent worker and deadline. The scheduler's resume timer is separate from the experimental request timer. A host test separately holds a synthetic worker after its result and verifies that authoritative verification starts only after the worker exits. These tests use controlled providers and worker behavior; they do not activate a production watchdog.

`pi.inactivityTimeoutSeconds` remains reserved and has no runtime effect. Tune the separately enforced dashboard display threshold `pi.providerSilenceWarningSeconds` for quiet requests and `pi.heartbeatIntervalSeconds` for observation frequency, not as provider timeouts; see [Pi execution activity](pi-activity.md).

## Add a required case

Add a uniquely named Node test, register the exact title in `PiWorkerGate.RequiredCases`, and register new source/test files in `WorkerInputs` in `tests/CFactory.Agents.Tests/PiWorkerGate.cs`. Do not add a Windows exclusion for new cases. Keep `PiWorkerGateContractTests` synthetic inventory fixtures in sync. Run both commands above and check the new named row. Missing, duplicate, failed, TODO, unexpectedly skipped or unregistered outcomes must be investigated, not suppressed.
