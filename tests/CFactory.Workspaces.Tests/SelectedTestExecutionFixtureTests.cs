using System.Xml.Linq;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class SelectedTestExecutionFixtureTests
{
    [Fact]
    public async Task Real_adapter_executes_only_selected_methods_and_reconciles_every_result()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CFactory.slnx")))
            root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Repository root not found");
        var dir = Path.Combine(Path.GetTempPath(), "cf-execute-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var runner = new ProcessCommandRunner();
        try
        {
            var lines = new List<string>();
            await runner.RunAsync(new("dotnet", ["--list-sdks"], dir, TimeSpan.FromMinutes(1)),
                s => { lines.Add(s); return Task.CompletedTask; }, default);
            var sdk = lines.Last(s => s.StartsWith("10.") && s.Contains('['));
            var console = Path.Combine(sdk[(sdk.IndexOf('[') + 1)..sdk.LastIndexOf(']')], sdk.Split(' ')[0], "vstest.console.dll");
            var targets = new Dictionary<string, SelectedTestDiscoveryTarget>();
            foreach (var name in new[] { "First", "Second" })
            {
                var projectDir = Path.Combine(dir, name);
                Directory.CreateDirectory(projectDir);
                foreach (var file in Directory.GetFiles(Path.Combine(root, "tests", "SelectedTestFixtures", name)))
                    File.Copy(file, Path.Combine(projectDir, Path.GetFileName(file)));
                lines.Clear();
                var build = await runner.RunAsync(new("dotnet", ["build", name + ".csproj", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"],
                    projectDir, TimeSpan.FromMinutes(2)), s => { lines.Add(s); return Task.CompletedTask; }, default);
                Assert.True(build.ExitCode == 0 && !build.TimedOut, string.Join(Environment.NewLine, lines));
                var output = Path.Combine(projectDir, "bin", "Debug", "net10.0");
                targets[name] = new(Path.Combine(projectDir, name + ".csproj"), "net10.0", Path.Combine(output, name + ".dll"), console,
                    Path.Combine(output, "xunit.runner.visualstudio.testadapter.dll"),
                    "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>");
            }
            const string prefix = "SelectedTestFixtures.First.FixtureTests.";
            var executor = new SelectedTestExecutor(runner);
            var invocation = 0;
            async Task<SelectedTestSelectionEvidence> Run(params SelectedTest[] requests)
            {
                var results = Path.Combine(dir, "results-" + invocation++);
                var evidence = await executor.ExecuteAsync(requests, targets, results, TimeSpan.FromMinutes(1));
                // Compare the COMPLETE raw result list before cleanup, not only reconciled requests.
                XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                var paths = Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories);
                var raw = paths.SelectMany(p => XDocument.Load(p).Descendants(ns + "UnitTestResult"))
                    .Select(r => ((string?)r.Attribute("testName"), (string?)r.Attribute("outcome")))
                    .OrderBy(r => r.Item1, StringComparer.Ordinal).ThenBy(r => r.Item2, StringComparer.Ordinal).ToArray();
                var actual = evidence.Projects.SelectMany(p => p.Actual).Select(a => ((string?)a.TestName, (string?)(a.Outcome switch
                {
                    SelectedTestOutcome.Passed => "Passed", SelectedTestOutcome.Failed => "Failed", SelectedTestOutcome.Skipped => "NotExecuted", _ => "invalid"
                }))).OrderBy(r => r.Item1, StringComparer.Ordinal).ThenBy(r => r.Item2, StringComparer.Ordinal).ToArray();
                Assert.Equal(raw, actual);
                return evidence;
            }

            var exact = await Run(new("First", prefix + "Exact"), new("Second", prefix + "Exact"));
            Assert.True(exact.Satisfied, string.Join(";", exact.Projects.Select(p => p.Error)));
            Assert.Equal(2, exact.Projects.Sum(p => p.Actual.Count));
            Assert.Equal("Custom display", Assert.Single(exact.Projects[0].Actual).TestName);
            Assert.All(exact.Projects.SelectMany(p => p.Actual), a => Assert.Equal(prefix + "Exact", a.Method));

            // A change in First's SharedContract selects one dependent consumer in Second, not its suite.
            // Second's unrelated test deliberately fails; a whole-project fallback would fail this fixture.
            var consumer = new SelectedTest("Second", "SelectedTestFixtures.Second.ConsumerTests.Shared_contract_regression");
            var selection = new ImpactSelection(true, null,
                [new(consumer, "First.SharedContract.Reply is consumed by Second; AC1 requires the delivered reply", ["AC1"])], []);
            Assert.Null(TestImpactEvidence.Validate(selection, ["AC1"], ["First", "Second"]));
            var consumerResults = await Run(consumer);
            var mapped = TestImpactEvidence.Reconcile(1, 1, selection, ["AC1"], consumerResults);
            Assert.True(mapped.Satisfied);
            Assert.Equal(consumer.Method, Assert.Single(Assert.Single(consumerResults.Projects).Actual).Method);
            Assert.Equal(SelectedTestOutcome.Passed, Assert.Single(Assert.Single(mapped.Criteria).Tests).Outcome);

            // Collision's deceptive display name cannot authorize its lowercase method; no bodies run.
            var marker = Path.Combine(Path.GetDirectoryName(targets["First"].AssemblyPath)!, "executed.marker");
            File.Delete(marker);
            var collision = await Run(new("First", prefix + "Collision"), new("First", prefix + "Missing"));
            Assert.False(collision.Satisfied);
            Assert.NotNull(collision.Projects[0].Error);
            Assert.Empty(collision.Projects[0].Actual);
            Assert.False(File.Exists(marker));

            var stale = await Run(new SelectedTest("First", prefix + "Absent"));
            Assert.False(stale.Satisfied);
            Assert.Null(stale.Projects[0].Error);
            Assert.Equal(SelectedTestOutcome.NotFound, Assert.Single(stale.Projects[0].Tests).Outcome);
            Assert.Empty(stale.Projects[0].Actual);
            var partial = await Run(new("First", prefix + "Exact"), new("First", prefix + "Absent"));
            Assert.False(partial.Satisfied);
            Assert.Equal(new[] { SelectedTestOutcome.Passed, SelectedTestOutcome.NotFound }, partial.Projects[0].Tests.Select(t => t.Outcome));
            Assert.Single(partial.Projects[0].Actual);
            foreach (var (method, outcome) in new[] { ("Skipped", SelectedTestOutcome.Skipped), ("Failure", SelectedTestOutcome.Failed) })
            {
                var result = await Run(new SelectedTest("First", prefix + method));
                Assert.False(result.Satisfied);
                Assert.Null(result.Projects[0].Error);
                Assert.Equal(outcome, Assert.Single(result.Projects[0].Tests).Outcome);
                Assert.Single(result.Projects[0].Actual);
            }
            var methodRows = await Run(new SelectedTest("First", prefix + "Rows"));
            Assert.True(methodRows.Satisfied);
            Assert.Equal(2, methodRows.Projects[0].Actual.Count);
            var rowName = methodRows.Projects[0].Actual[0].TestName;
            var rows = await Run(new SelectedTest("First", prefix + "Rows", rowName));
            Assert.True(rows.Satisfied);
            var row = Assert.Single(rows.Projects[0].Tests);
            Assert.Equal(prefix + "Rows", row.ExecutedGroup);
            Assert.NotNull(row.FallbackReason);
            Assert.Equal(2, row.GroupActual.Count);
            Assert.All(row.GroupActual, a => Assert.Equal(prefix + "Rows", a.Method));
            Assert.Single(row.Actual);
            var absentRow = await Run(new SelectedTest("First", prefix + "Rows", "absent row"));
            Assert.False(absentRow.Satisfied);
            Assert.Equal(SelectedTestOutcome.NotFound, Assert.Single(absentRow.Projects[0].Tests).Outcome);
            Assert.Equal(2, absentRow.Projects[0].Actual.Count);
            var failingRows = await Run(new SelectedTest("First", prefix + "FailingRows"));
            Assert.False(failingRows.Satisfied);
            var passingRow = failingRows.Projects[0].Actual.Single(a => a.Outcome == SelectedTestOutcome.Passed).TestName;
            var sibling = await Run(new SelectedTest("First", prefix + "FailingRows", passingRow));
            Assert.False(sibling.Satisfied);
            Assert.Equal(SelectedTestOutcome.Failed, Assert.Single(sibling.Projects[0].Tests).Outcome);
            Assert.Equal(2, sibling.Projects[0].Actual.Count);
        }
        finally { Directory.Delete(dir, true); }
    }
}
