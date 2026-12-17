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
    public void Prerequisite_probes_reject_missing_or_unsupported_tools(string fixture)
    {
        var errors = PiWorkerGate.CheckPrerequisites((exe, _) => fixture switch
        {
            "missing-node" when exe == "node" => throw new System.IO.FileNotFoundException(),
            "old-node" when exe == "node" => new(0, "v22.18.9"),
            "prerelease-node" when exe == "node" => new(0, "v22.19.0-rc.1"),
            "release-boundary" when exe == "node" => new(0, "v22.19.0"),
            "missing-npm" when exe == "npm" => throw new System.IO.FileNotFoundException(),
            _ => new(0, exe == "node" ? "v24.19.0" : "11.11.0")
        });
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

    private sealed class FixtureDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("pi gate-").FullName;

        internal void Write(string name, string content) => File.WriteAllText(System.IO.Path.Combine(Path, name), content);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
