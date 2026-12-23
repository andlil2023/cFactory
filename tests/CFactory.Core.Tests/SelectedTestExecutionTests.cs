using System.Xml.Linq;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class SelectedTestExecutionTests
{
    [Fact]
    public async Task Routes_two_projects_and_multiple_methods_with_invocation_local_evidence()
    {
        using var f = new Fixture();
        var result = await f.Run(new("one", "Example.Tests.A"), new("one", "Example.Tests.B"), new("two", "Example.Tests.A"));
        Assert.True(result.Satisfied);
        Assert.Equal(2, f.Discoveries.Count);
        Assert.Equal(2, f.Commands.Count);
        for (var i = 0; i < 2; i++)
        {
            var key = i == 0 ? "one" : "two";
            var filter = i == 0 ? "FullyQualifiedName=Example.Tests.A|FullyQualifiedName=Example.Tests.B" : "FullyQualifiedName=Example.Tests.A";
            Assert.Equal((f.Targets[key], filter), f.Discoveries[i]);
            Assert.Equal(f.Targets[key].ConsolePath, f.Commands[i].Args[0]);
            Assert.Equal(f.Targets[key].AssemblyPath, f.Commands[i].Args[1]);
            Assert.Contains("/Framework:net10.0", f.Commands[i].Args);
            Assert.Contains("/TestAdapterPath:" + Path.GetDirectoryName(f.Targets[key].AdapterPath), f.Commands[i].Args);
            Assert.Contains("/TestCaseFilter:" + filter, f.Commands[i].Args);
            var settingsPath = Assert.Single(f.Commands[i].Args, a => a.StartsWith("/Settings:"))[10..];
            Assert.Equal(f.Targets[key].RunSettings, File.ReadAllText(settingsPath));
            Assert.Null(result.Projects[i].Error);
            Assert.All(result.Projects[i].Tests, t => Assert.Equal(SelectedTestOutcome.Passed, t.Outcome));
        }
        Assert.NotEqual(f.Results[0], f.Results[1]);
    }

    [Theory]
    [InlineData("NotExecuted", SelectedTestOutcome.Skipped)]
    [InlineData("missing", SelectedTestOutcome.NotFound)]
    [InlineData("Failed", SelectedTestOutcome.Failed)]
    public async Task One_projects_pass_cannot_supply_another_projects_evidence(string outcome, SelectedTestOutcome expected)
    {
        using var f = new Fixture { SecondOutcome = outcome };
        var result = await f.Run(new("one", "Example.Tests.A"), new("two", "Example.Tests.A"));
        Assert.False(result.Satisfied);
        Assert.True(result.Projects[0].Satisfied);
        Assert.Equal(expected, Assert.Single(result.Projects[1].Tests).Outcome);
    }

    [Theory]
    [InlineData("unknown", "Example.Tests.A")]
    [InlineData("two", "Example.Tests.A|Name=Other")]
    [InlineData("two", "")]
    public async Task Invalid_input_prevents_all_dispatch(string project, string method)
    {
        using var f = new Fixture();
        var result = await f.Run(new("one", "Example.Tests.A"), new(project, method));
        Assert.False(result.Satisfied);
        Assert.Empty(f.Discoveries);
        Assert.Empty(f.Commands);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("collision")]
    [InlineData("wrong-target")]
    [InlineData("wrong-filter")]
    public async Task Unsafe_discovery_cannot_dispatch_execution(string mode)
    {
        using var f = new Fixture { DiscoveryMode = mode };
        var result = await f.Run(new SelectedTest("one", "Example.Tests.A"));
        Assert.False(result.Satisfied);
        Assert.Single(f.Discoveries);
        Assert.Empty(f.Commands);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("partial")]
    public async Task Safe_missing_matches_do_not_widen_filter(string mode)
    {
        using var f = new Fixture { DiscoveryMode = mode, OmitB = true };
        var result = await f.Run(new("one", "Example.Tests.A"), new("one", "Example.Tests.B"));
        Assert.False(result.Satisfied);
        Assert.Null(result.Projects[0].Error);
        Assert.Equal(SelectedTestOutcome.NotFound, result.Projects[0].Tests[1].Outcome);
        Assert.Single(f.Commands);
        Assert.Contains("/TestCaseFilter:FullyQualifiedName=Example.Tests.A|FullyQualifiedName=Example.Tests.B", f.Commands[0].Args);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("null-exit")]
    [InlineData("nonzero")]
    [InlineData("start")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("not-trx")]
    [InlineData("extra")]
    public async Task Incomplete_or_invalid_execution_never_satisfies_selection(string mode)
    {
        using var f = new Fixture { ExecutionMode = mode };
        File.WriteAllText(Path.Combine(f.Root, "results.trx"), Trx([("Example.Tests.A", "Passed")]));
        var result = await f.Run(new SelectedTest("one", "Example.Tests.A"));
        Assert.False(result.Satisfied);
        Assert.NotNull(result.Projects[0].Error);
        Assert.Single(f.Commands);
    }

    [Fact]
    public async Task Refused_target_never_dispatches_discovery_or_execution()
    {
        using var f = new Fixture();
        f.Targets["one"] = f.Targets["one"] with { Framework = "net8.0" };
        Assert.False((await f.Run(new SelectedTest("one", "Example.Tests.A"))).Satisfied);
        Assert.Empty(f.Discoveries);
        Assert.Empty(f.Commands);
    }

    internal static string Trx(IEnumerable<(string Method, string Outcome)> values)
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var rows = values.ToArray();
        static string Id(int i) => $"00000000-0000-0000-0000-{i + 1:x12}";
        return new XElement(ns + "TestRun",
            new XElement(ns + "Results", rows.Select((r, i) => new XElement(ns + "UnitTestResult",
                new XAttribute("testId", Id(i)), new XAttribute("testName", r.Method), new XAttribute("outcome", r.Outcome)))),
            new XElement(ns + "TestDefinitions", rows.Select((r, i) => new XElement(ns + "UnitTest", new XAttribute("id", Id(i)),
                new XElement(ns + "TestMethod", new XAttribute("className", r.Method[..r.Method.LastIndexOf('.')]),
                    new XAttribute("name", r.Method[(r.Method.LastIndexOf('.') + 1)..])))))).ToString();
    }

    private sealed class Fixture : ICommandRunner, IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-selection-" + Guid.NewGuid().ToString("N"));
        public Dictionary<string, SelectedTestDiscoveryTarget> Targets { get; } = [];
        public List<(SelectedTestDiscoveryTarget, string)> Discoveries { get; } = [];
        public List<CommandRequest> Commands { get; } = [];
        public List<string> Results { get; } = [];
        public string DiscoveryMode { get; init; } = "normal";
        public string ExecutionMode { get; init; } = "normal";
        public string SecondOutcome { get; init; } = "Passed";
        public bool OmitB { get; init; }
        public Fixture()
        {
            foreach (var key in new[] { "one", "two" })
            {
                var dir = Path.Combine(Root, key);
                Directory.CreateDirectory(dir);
                string Touch(string name) { var path = Path.Combine(dir, name); File.WriteAllText(path, ""); return path; }
                Targets[key] = new(Touch("test.csproj"), "net10.0", Touch("test.dll"), Touch("vstest.console.dll"),
                    Touch("xunit.testadapter.dll"), "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>");
            }
        }
        public Task<SelectedTestSelectionEvidence> Run(params SelectedTest[] requests) =>
            new SelectedTestExecutor(this, Discover).ExecuteAsync(requests, Targets, Root, TimeSpan.FromMinutes(1));
        private Task<SelectedTestDiscoveryResult> Discover(SelectedTestDiscoveryTarget target, string filter)
        {
            Discoveries.Add((target, filter));
            var names = filter.Split('|').Select(s => s[19..]).ToArray();
            var tests = names.Select(m => new DiscoveredSelectedTest(m, "Custom display")).ToList();
            if (DiscoveryMode == "zero") tests.Clear();
            if (DiscoveryMode == "partial") tests.RemoveAt(tests.Count - 1);
            if (DiscoveryMode == "collision") tests.Add(new(names[0].ToLowerInvariant(), names[0]));
            return Task.FromResult(new SelectedTestDiscoveryResult(
                DiscoveryMode == "wrong-target" ? target with { Framework = "net8.0" } : target,
                DiscoveryMode == "wrong-filter" ? "other" : filter, tests, DiscoveryMode != "incomplete", null));
        }
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Commands.Add(request);
            if (ExecutionMode == "start") throw new CommandStartException("Cannot start");
            var dir = request.Args.Single(a => a.StartsWith("/ResultsDirectory:"))[18..];
            var path = Path.Combine(dir, "results.trx");
            Results.Add(path);
            var methods = request.Args.Single(a => a.StartsWith("/TestCaseFilter:"))[16..].Split('|').Select(s => s[19..]);
            var outcome = request.Args[1] == Targets["two"].AssemblyPath ? SecondOutcome : "Passed";
            var rows = methods.Where(m => !(OmitB && m.EndsWith(".B")) && outcome != "missing").Select(m => (m, outcome)).ToList();
            if (ExecutionMode == "extra") rows.Add(("Unrequested.Tests.Fact", "Passed"));
            if (ExecutionMode != "missing") File.WriteAllText(path, ExecutionMode switch
            {
                "malformed" => "<", "not-trx" => "<Other/>", _ => Trx(rows)
            });
            return Task.FromResult(new CommandResult(ExecutionMode is "null-exit" or "timeout" ? null :
                ExecutionMode == "nonzero" || outcome == "Failed" ? 1 : 0, ExecutionMode == "timeout", TimeSpan.Zero));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
