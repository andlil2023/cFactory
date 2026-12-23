using System.Diagnostics;
using System.Text.Json;

namespace CFactory.Agents.Tests;

public sealed class PiWorkerGateContractTests
{
    private const string Required = "a provider request that fails for a passing reason is run again, and each failure is logged";
    private const string Exclusion = "search probes only starting directory traversal and tolerates a long probe path";
    private const string SecondExclusion = "file search rejects a parent replaced during open before reading";
    private static readonly string[] TrackedWindowsExclusions = [Exclusion, SecondExclusion];

    [Fact]
    public void Rejects_failed_case_even_when_process_exits_successfully()
    {
        var errors = PiWorkerGate.Validate([Required], [new(Required, "failed", "fixture failure")], 0, false);
        Assert.Contains(errors, error => error.Contains(Required) && error.Contains("failed") && error.Contains("fixture failure"));
    }

    [Fact]
    public void Rejects_missing_case_even_when_an_exclusion_is_not_reported()
    {
        var errors = PiWorkerGate.Validate([Required, Exclusion], [new(Required, "passed")], 0, true);
        Assert.Contains(errors, error => error.Contains(Exclusion) && error.Contains("missing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rejects_skip_for_required_case(bool windows)
    {
        var errors = PiWorkerGate.Validate([Required], [new(Required, "skipped")], 0, windows);
        Assert.Contains(errors, error => error.Contains(Required) && error.Contains("skipped"));
    }

    [Fact]
    public void Accepts_only_observed_exact_windows_exclusion()
    {
        foreach (var exclusion in TrackedWindowsExclusions)
        {
            Assert.Empty(PiWorkerGate.Validate([exclusion], [new(exclusion, "skipped")], 0, true));
            Assert.Contains(PiWorkerGate.Validate([exclusion], [new(exclusion, "skipped")], 0, false), e => e.Contains(exclusion) && e.Contains("unexpectedly skipped"));
            Assert.Contains(PiWorkerGate.Validate([Required, exclusion], [new(Required, "passed")], 0, true), e => e.Contains(exclusion) && e.Contains("missing"));
        }
        var unregisteredSkip = PiWorkerGate.Validate([Required], [new(Required, "passed"), new("extra skipped case", "skipped")], 0, false);
        Assert.Contains(unregisteredSkip, e => e.Contains("extra skipped case") && e.Contains("unexpectedly skipped"));
    }

    [Fact]
    public async Task Each_pinned_windows_exclusion_is_accepted_only_when_observed_by_the_full_gate()
    {
        using var fixture = new FixtureDirectory();
        fixture.Write("fixture.cjs", "process.stdout.write(require('node:fs').readFileSync('report.json', 'utf8')); ");
        foreach (var exclusion in TrackedWindowsExclusions)
        {
            var complete = PiWorkerGate.RequiredCases.Select(name => new
            {
                name,
                status = TrackedWindowsExclusions.Contains(name, StringComparer.Ordinal) ? "skipped" : "passed"
            }).ToArray();
            var included = JsonSerializer.Serialize(new { tests = complete });
            var accepted = await RunFixture(included, fixture.Path, isWindows: true);
            Assert.Empty(accepted);

            var omitted = JsonSerializer.Serialize(new { tests = complete.Where(test => test.name != exclusion) });
            var rejected = await RunFixture(omitted, fixture.Path, isWindows: true);
            Assert.Contains(rejected, error => error.Contains(exclusion) && error.Contains("missing"));
            var offWindows = await RunFixture(included, fixture.Path, isWindows: false);
            Assert.Contains(offWindows, error => error.Contains(exclusion) && error.Contains("unexpectedly skipped"));
        }

        async Task<IReadOnlyList<string>> RunFixture(string json, string directory, bool isWindows)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "report.json"), json);
            // Exercise the production process runner and common report validator with a real child.
            return await PiWorkerGate.RunSuiteReport(PiWorkerGate.NodeExecutable,
                ["fixture.cjs"], directory, isWindows, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void Rejects_empty_and_malformed_reports_and_process_failure_independently()
    {
        Assert.Contains(PiWorkerGate.Validate([Required], [], 0, false), e => e.Contains("no valid case results"));
        Assert.Contains(PiWorkerGate.Validate([Required], [new(Required, "unknown")], 0, false), e => e.Contains("Malformed"));
        var errors = PiWorkerGate.Validate([Required], [new(Required, "passed")], 17, false);
        Assert.Contains(errors, e => e.Contains("exited with code 17"));
    }

    [Theory]
    [InlineData("skipped", 0, "unexpectedly skipped")]
    [InlineData("failed", 0, "fixture failure")]
    [InlineData("passed", 17, "exited with code 17")]
    public void Report_and_process_contract_preserves_named_diagnostics(string status, int exitCode, string expected)
    {
        var report = $$"""{"tests":[{"name":"{{Required}}","status":"{{status}}","error":"fixture failure"}]}""";
        var errors = status == "passed" && exitCode != 0
            ? PiWorkerGate.Validate([Required], PiWorkerGate.Parse(report), exitCode, false)
            : PiWorkerGate.ValidateReport(report, exitCode, false);
        if (exitCode != 0)
            Assert.Contains(errors, error => error.Contains(expected));
        else
            Assert.Contains(errors, error => error.Contains(Required) && error.Contains(expected));
    }

    [Fact]
    public void Rejects_malformed_json_and_names_prerequisite_failure()
    {
        Assert.ThrowsAny<Exception>(() => PiWorkerGate.Parse("{}"));
        var message = PiWorkerGate.PrerequisiteFailure("npm ci --offline", "cache unavailable");
        Assert.Contains("npm ci --offline", message);
        Assert.Contains("cache unavailable", message);
    }

    [Theory]
    [InlineData("missing-node")]
    [InlineData("old-node")]
    [InlineData("prerelease-node")]
    [InlineData("release-boundary")]
    [InlineData("missing-npm")]
    public async Task Prerequisite_probes_reject_missing_or_unsupported_tools(string fixture)
    {
        var errors = await PiWorkerGate.CheckPrerequisites((exe, _) => Task.FromResult<PiWorkerGate.ProcessResult>(fixture switch
        {
            "missing-node" when exe == "node" => throw new System.IO.FileNotFoundException(),
            "old-node" when exe == "node" => new(0, "v22.18.9"),
            "prerelease-node" when exe == "node" => new(0, "v22.19.0-rc.1"),
            "release-boundary" when exe == "node" => new(0, "v22.19.0"),
            "missing-npm" when exe == "npm" => throw new System.IO.FileNotFoundException(),
            _ => new(0, exe == "node" ? "v24.19.0" : "11.11.0")
        }));
        if (fixture == "release-boundary")
        {
            Assert.Empty(errors);
            return;
        }
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains(fixture is "old-node" or "prerelease-node" ? "Node version" : fixture == "missing-node" ? "node --version" : "npm --version"));
    }

    [Fact]
    public async Task Offline_install_failure_reports_cache_stage_and_recovery()
    {
        using var fixture = new FixtureDirectory();
        var cache = Directory.CreateDirectory(Path.Combine(fixture.Path, "empty-cache")).FullName;
        fixture.Write("package.json", """
            {"name":"gate-fixture","version":"1.0.0","dependencies":{"typebox":"1.3.27"}}
            """);
        // A real, dependency-free lock entry from the worker lockfile, not an invalid package.
        fixture.Write("package-lock.json", """
            {
              "name":"gate-fixture", "version":"1.0.0", "lockfileVersion":3, "requires":true,
              "packages":{
                "":{"name":"gate-fixture","version":"1.0.0","dependencies":{"typebox":"1.3.27"}},
                "node_modules/typebox":{
                  "version":"1.3.27",
                  "resolved":"https://registry.npmjs.org/typebox/-/typebox-1.3.27.tgz",
                  "integrity":"sha512-zu+jc1pcy4UiNThxikUr36f0Rybk9PEeCg/NE6adeWr/SKsdNO4EzZHYRDlv2YCVAfj3Odq3dESSo/jNyoBXzA=="
                }
              }
            }
            """);
        var result = await PiWorkerGate.RunOfflineInstall(fixture.Path, cache);
        Assert.True(result.ExitCode.HasValue, "npm must start; startup failure is not a cache miss: " + result.StandardError);
        Assert.NotEqual(0, result.ExitCode.GetValueOrDefault());
        Assert.Contains("ENOTCACHED", result.StandardError, StringComparison.OrdinalIgnoreCase);

        var error = Assert.Single(PiWorkerGate.ValidateOfflineInstall(result));
        Assert.Contains("npm ci --offline", error);
        Assert.Contains("ENOTCACHED", error);
        Assert.Contains("prewarm the trusted npm cache for this user", error);
    }

    [Fact]
    public async Task Missing_executable_reports_startup_failure_instead_of_a_report_error()
    {
        using var fixture = new FixtureDirectory();
        var missing = Path.Combine(fixture.Path, "missing-node.exe");
        var errors = await PiWorkerGate.RunSuiteReport(missing, [], fixture.Path, false, TimeSpan.FromSeconds(10));
        Assert.Contains("Node test process startup", Assert.Single(errors));
    }

    [Theory]
    [InlineData("required-skip", 0, Required, "unexpectedly skipped")]
    [InlineData("failed", 0, Required, "failed: fixture reason")]
    [InlineData("valid", 17, "exited with code 17", null)]
    [InlineData("missing-exclusion", 0, Exclusion, "missing")]
    [InlineData("empty", 0, "no valid case results", null)]
    [InlineData("valid", 0, null, null)]
    [InlineData("malformed", 17, "Node test report", "exited with code 17")]
    public async Task Structured_fixture_report_is_validated_with_process_exit_together(
        string scenario, int exitCode, string? expected, string? detail)
    {
        using var fixture = new FixtureDirectory();
        // Start from the complete inventory so a lone regression cannot hide among missing-case errors.
        var tests = PiWorkerGate.RequiredCases
            .Where(name => scenario != "empty" && !(scenario == "missing-exclusion" && name == Exclusion))
            .Select(name => new
            {
                name,
                status = (scenario, name) switch
                {
                    ("required-skip", Required) => "skipped",
                    ("failed", Required) => "failed",
                    _ => TrackedWindowsExclusions.Contains(name, StringComparer.Ordinal) ? "skipped" : "passed"
                },
                error = scenario == "failed" && name == Required ? "fixture reason" : null
            });
        fixture.Write("report.json", scenario == "malformed" ? "{" : JsonSerializer.Serialize(new { tests }));
        fixture.Write("fixture.cjs", """
            const { readFileSync } = require('node:fs');
            process.stdout.write(readFileSync('report.json'));
            process.exitCode = Number(process.argv[2]);
            """);

        var errors = await PiWorkerGate.RunSuiteReport(PiWorkerGate.NodeExecutable,
            ["fixture.cjs", exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            fixture.Path, isWindows: true, timeout: TimeSpan.FromSeconds(10));
        if (expected is null)
        {
            Assert.Empty(errors);
        }
        else if (scenario == "empty")
        {
            Assert.Contains(errors, error => error.Contains(expected));
            Assert.Contains(errors, error => error.Contains(Required) && error.Contains("missing"));
        }
        else if (scenario == "malformed")
        {
            Assert.Equal(2, errors.Count);
            Assert.Contains(errors, error => error.Contains(expected));
            Assert.Contains(errors, error => error.Contains(detail!));
        }
        else
        {
            var error = Assert.Single(errors);
            Assert.Contains(expected, error);
            if (detail is not null) Assert.Contains(detail, error);
        }
    }

    [Theory]
    [InlineData(true, "local-data", "local-data", "npm-cache")]
    [InlineData(false, "local-data", "profile", ".npm")]
    public void Default_cache_matches_npm_for_the_platform(bool windows, string localAppData, string root, string suffix) =>
        Assert.Equal(Path.Combine(root, suffix), PiWorkerGate.DefaultCacheDirectory("profile", localAppData, windows));

    [Theory]
    [InlineData("additional.test.mjs")]
    [InlineData("test/additional.cjs")]
    public async Task Candidate_gate_rejects_unregistered_files_that_standalone_node_discovers(string file)
    {
        using var source = WorkerFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source.Path, file))!);
        var import = file.EndsWith(".mjs", StringComparison.Ordinal)
            ? "import { test } from 'node:test'; "
            : "const {test} = require('node:test'); ";
        source.Write(file, import + "test('additional candidate test', () => { throw Error('new failure'); });");
        var standalone = await PiWorkerGate.RunProcess(PiWorkerGate.NodeExecutable, ["--test"], source.Path,
            "standalone discovery fixture", TimeSpan.FromSeconds(10));
        Assert.Equal(1, standalone.ExitCode);
        // Node versions may render the TAP failure as either `not ok` or the
        // spec reporter's `✖` marker; assert the actual failing case, not a format.
        Assert.True(standalone.StandardOutput.Contains("additional candidate test", StringComparison.Ordinal),
            standalone.StandardOutput);
        Assert.True(standalone.StandardOutput.Contains("new failure", StringComparison.Ordinal),
            standalone.StandardOutput);
        Assert.Contains("new failure", standalone.StandardOutput);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PiWorkerGate.InStagedWorker(source.Path,
            stage => PiWorkerGate.RunCandidateTests(stage, OperatingSystem.IsWindows())));
        Assert.Contains(file, error.Message);
        Assert.Contains("not registered", error.Message);
    }

    [Fact]
    public void Runner_local_stages_are_unique_and_do_not_change_global_temp()
    {
        using var root = new FixtureDirectory();
        var originalTemp = Path.GetTempPath();
        var first = PiWorkerGate.CreateStage(root.Path);
        var second = PiWorkerGate.CreateStage(root.Path);
        Assert.Equal(Path.GetFullPath(root.Path), Path.GetDirectoryName(first));
        Assert.Equal(Path.GetFullPath(root.Path), Path.GetDirectoryName(second));
        Assert.NotEqual(first, second);
        Assert.True(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
        Assert.Equal(originalTemp, Path.GetTempPath());
        Assert.Throws<ArgumentException>(() => PiWorkerGate.CreateStage("relative-runner-temp"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Local_stages_keep_using_system_temp_without_a_runner(string? runnerTemp)
    {
        var stage = PiWorkerGate.CreateStage(runnerTemp);
        try
        {
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                Path.GetDirectoryName(stage));
            Assert.True(Directory.Exists(stage));
        }
        finally { Directory.Delete(stage); }
    }

    [Fact]
    public async Task Private_stages_start_clean_and_are_removed_after_success_and_named_case_failure()
    {
        using var source = WorkerFixture();
        var worker = Path.Combine(source.Path, "worker.mjs");
        var original = File.ReadAllText(worker);
        Directory.CreateDirectory(Path.Combine(source.Path, "node_modules"));
        source.Write(".npmrc", "ignore-scripts=false");
        string? failedStage = null;
        var firstStage = await PiWorkerGate.InStagedWorker(source.Path, async first =>
        {
            Assert.False(Directory.Exists(Path.Combine(first, "node_modules")));
            Assert.False(File.Exists(Path.Combine(first, ".npmrc")));
            Assert.Equal(original, File.ReadAllText(Path.Combine(first, "worker.mjs")));
            Directory.CreateDirectory(Path.Combine(first, "node_modules"));
            File.WriteAllText(Path.Combine(first, "worker.mjs"), "// local modification");

            var failure = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => PiWorkerGate.InStagedWorker(source.Path, async second =>
            {
                failedStage = second;
                Assert.NotEqual(first, second);
                Assert.False(Directory.Exists(Path.Combine(second, "node_modules")));
                Assert.Equal(original, File.ReadAllText(Path.Combine(second, "worker.mjs")));
                var report = await PiWorkerGate.RunCandidateTests(second, OperatingSystem.IsWindows());
                Assert.Contains(report.Cases, row => row.Name == "fixture control" && row.Status == "passed");
                PiWorkerSuiteTests.AssertObservedCase(new(second, report), new(Required, false));
                return second;
            }));
            Assert.Contains($"Node case '{Required}' was failed", failure.Message);
            Assert.Contains("fixture provider failure", failure.Message);
            Assert.NotNull(failedStage);
            Assert.False(Directory.Exists(failedStage));
            return first;
        });
        Assert.False(Directory.Exists(firstStage));
        Assert.Equal(original, File.ReadAllText(worker));
        Assert.True(Directory.Exists(Path.Combine(source.Path, "node_modules")));
    }

    [Fact]
    public async Task Timeout_kills_descendant_after_parent_exits_and_removes_stage()
    {
        using var source = WorkerFixture();
        string? stage = null;
        var run = PiWorkerGate.InStagedWorker(source.Path, directory =>
        {
            stage = directory;
            // Script files avoid nested command-line quoting. The parent stays until
            // the test holds both process handles, so launch failure is not a timeout.
            File.WriteAllText(Path.Combine(directory, "parent.cjs"), """
                const fs = require('node:fs');
                const path = require('node:path');
                const [signals] = process.argv.slice(2);
                // On Windows, libuv puts non-detached children in its own kill-on-close
                // job. Avoid that job so the child survives the Node parent's exit.
                // Detaching does not break away from the .NET runner's job.
                const child = require('node:child_process').spawn(process.execPath,
                    [path.resolve('child.cjs'), signals, String(process.pid)],
                    {cwd: signals, detached: true, stdio: ['ignore', 'inherit', 'inherit']});
                child.unref();
                const timer = setInterval(() => {
                    if (fs.existsSync(path.join(signals, 'exit-parent'))) clearInterval(timer);
                }, 20);
                """);
            File.WriteAllText(Path.Combine(directory, "child.cjs"), """
                const fs = require('node:fs');
                const path = require('node:path');
                const [signals, parent] = process.argv.slice(2);
                const ready = path.join(signals, 'ready');
                fs.writeFileSync(ready + '.tmp', JSON.stringify([Number(parent), process.pid]));
                fs.renameSync(ready + '.tmp', ready);
                const timer = setInterval(() => {
                    if (!fs.existsSync(path.join(signals, 'parent-exited'))) return;
                    clearInterval(timer);
                    // Prove the inherited stdout is still usable after the parent exits.
                    fs.writeSync(1, 'descendant still holds stdout\n');
                    fs.writeFileSync(path.join(signals, 'wrote-after-exit'), '');
                }, 20);
                // Safety net if a regression prevents the test from obtaining the PID.
                setTimeout(() => {}, 20000);
                """);
            return PiWorkerGate.RunProcess(PiWorkerGate.NodeExecutable, ["parent.cjs", source.Path],
                directory, "descendant fixture", TimeSpan.FromSeconds(8));
        });
        Process? child = null;
        try
        {
            using var setupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await WaitForSignal("ready", setupDeadline.Token);
            var pids = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(Path.Combine(source.Path, "ready")))!;
            child = Process.GetProcessById(pids[1]);
            _ = child.SafeHandle;
            using var parent = Process.GetProcessById(pids[0]);
            _ = parent.SafeHandle;
            source.Write("exit-parent", "");
            await parent.WaitForExitAsync(setupDeadline.Token);
            // Process.ExitCode is not reliably available for this externally spawned PID
            // on every Unix test host; WaitForExitAsync is the portable exit observation.
            source.Write("parent-exited", "");
            // Confirm the child wrote to the inherited pipe after the parent exited
            // and remains alive with that pipe open before the deadline.
            await WaitForSignal("wrote-after-exit", setupDeadline.Token);
            Assert.False(child.HasExited, "Fixture must have a living descendant after its parent exits.");
            // Linux Process.HasExited for a non-child can lag the kernel's exit
            // notification. Check the same procfs entry on both sides of the deadline.
            var procEntry = $"/proc/{pids[1]}";
            if (OperatingSystem.IsLinux()) Assert.True(Directory.Exists(procEntry));

            var error = await Assert.ThrowsAsync<TimeoutException>(() => run);
            Assert.Contains("descendant fixture", error.Message);
            Assert.Contains("stdout-drained=False", error.Message);
            Assert.Contains("descendant still holds stdout", error.Message);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("process-exited=True", error.Message);
                Assert.Contains("job-empty=False", error.Message);
            }
            if (OperatingSystem.IsLinux())
                Assert.False(Directory.Exists(procEntry), "Detached descendant must already be terminated and reaped at return.");
            else
                Assert.True(child.HasExited, "Detached descendant must be terminated before the staged runner returns.");
            Assert.NotNull(stage);
            Assert.False(Directory.Exists(stage));
        }
        finally
        {
            // Do not leak the fixture child if containment or an assertion regresses.
            using (child)
                if (child is { HasExited: false } && (!OperatingSystem.IsLinux() || Directory.Exists($"/proc/{child.Id}")))
                    child.Kill();
            await Record.ExceptionAsync(() => run);
        }

        async Task WaitForSignal(string signal, CancellationToken token)
        {
            while (!File.Exists(Path.Combine(source.Path, signal)))
            {
                if (run.IsCompletedSuccessfully)
                {
                    var result = await run;
                    Assert.Fail($"Fixture returned before '{signal}' (exit: {result.ExitCode}): {result.StandardError} {result.StandardOutput}");
                }
                if (run.IsCompleted) await run;
                await Task.Delay(20, token);
            }
        }
    }

    [Fact]
    public async Task Timed_out_process_does_not_leave_its_worker_stage()
    {
        using var source = WorkerFixture();
        string? timedOutStage = null;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => PiWorkerGate.InStagedWorker(source.Path, async stage =>
        {
            timedOutStage = stage;
            var logs = Directory.CreateDirectory(Path.Combine(stage, ".gate-temp", "npm-logs"));
            File.WriteAllText(Path.Combine(logs.FullName, "fixture-debug.log"), "fixture npm diagnostic");
            return await PiWorkerGate.RunProcess(PiWorkerGate.NodeExecutable,
                ["-e", "console.log('fixture stdout'); console.error('fixture stderr'); setInterval(() => {}, 1000)"],
                stage, "fixture Node process", TimeSpan.FromSeconds(2));
        }));
        Assert.Contains("fixture Node process", error.Message);
        Assert.Contains("timed out", error.Message);
        Assert.Contains("process-exited=False", error.Message);
        Assert.Contains("stdout-drained=False", error.Message);
        Assert.Contains("stderr-drained=False", error.Message);
        Assert.Contains("stdout tail: fixture stdout", error.Message);
        Assert.Contains("stderr tail: fixture stderr", error.Message);
        Assert.Contains("npm log tail: fixture npm diagnostic", error.Message);
        Assert.NotNull(timedOutStage);
        Assert.False(Directory.Exists(timedOutStage));
    }

    private static FixtureDirectory WorkerFixture()
    {
        var source = new FixtureDirectory();
        try
        {
            source.Write("package.json", "{}");
            source.Write("package-lock.json", "{}");
            foreach (var file in new[] { "worker.mjs", "events.mjs", "session.mjs", "workspace.mjs", "activity.mjs", "request-inactivity.mjs" })
                source.Write(file, $"// fixture input: {file}");
            source.Write("worker.test.mjs", $$"""
                import { test } from 'node:test';
                test({{JsonSerializer.Serialize(Required)}}, () => { throw new Error('fixture provider failure'); });
                """);
            source.Write("test-results.test.mjs", "import { test } from 'node:test'; test('fixture control', () => {});");
            source.Write("request-inactivity.test.mjs", "// fixture input");
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private sealed class FixtureDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("pi gate-").FullName;

        internal void Write(string name, string content) => File.WriteAllText(System.IO.Path.Combine(Path, name), content);

        public void Dispose()
        {
            IOException? last = null;
            for (var attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch (IOException ex) when (attempt < 29)
                {
                    last = ex;
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException ex) when (attempt < 29)
                {
                    last = new IOException(ex.Message, ex);
                    Thread.Sleep(100);
                }
            }
            if (Directory.Exists(Path)) throw new IOException($"Could not remove fixture directory '{Path}'.", last);
        }
    }
}
