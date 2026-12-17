using CFactory.Core.TestImpact;
using Xunit.Abstractions;

namespace CFactory.Agents.Tests;

public sealed class PiWorkerSuiteTests(PiWorkerSuiteTests.SuiteFixture fixture) : IClassFixture<PiWorkerSuiteTests.SuiteFixture>
{
    [Fact]
    public void Worker_only_diff_with_requested_bridge_selects_real_suite_methods_directly()
    {
        const string fixturePath = "tests/CFactory.Agents.Tests/PiWorkerSuiteTests.cs";
        var root = Path.GetFullPath(Path.Combine(PiWorkerGate.CandidateSource(), "..", "..", ".."));
        var assembly = typeof(PiWorkerSuiteTests).Assembly;
        using var image = File.OpenRead(assembly.Location);
        var map = ReferenceMapReader.Read([new AssemblyImage(assembly.GetName().Name!, image, true)]);
        var request = new SelectionRequest(new ChangeSet([], ["src/CFactory.Agents/pi-worker/events.mjs"]),
            ["src/CFactory.Agents/CFactory.Agents.csproj", "tests/CFactory.Agents.Tests/CFactory.Agents.Tests.csproj"],
            [fixturePath], path => File.ReadAllText(Path.Combine(root, path)), []);
        var direct = TestSelector.Select(map, request).Direct.Select(test => test.FullyQualifiedName);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Candidate_Node_case_has_a_named_observed_result)}", direct);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Candidate_suite_is_complete_and_staged_in_a_private_directory)}", direct);
        Assert.Empty(TestSelector.Select(map, request with { FixtureFiles = [] }).Direct);
    }

    public static IEnumerable<object[]> Node_cases => PiWorkerGate.RequiredCases.Select(name => new object[]
    {
        new NodeCase(name, OperatingSystem.IsWindows() && PiWorkerGate.WindowsExclusions.ContainsKey(name))
    });

    [Theory]
    [MemberData(nameof(Node_cases))]
    public async Task Candidate_Node_case_has_a_named_observed_result(NodeCase nodeCase) =>
        AssertObservedCase(await fixture.Run.Value, nodeCase);

    [Fact]
    public async Task Candidate_suite_is_complete_and_staged_in_a_private_directory()
    {
        var result = await fixture.Run.Value;
        Assert.True(result.Report.Errors.Count == 0, string.Join(Environment.NewLine, result.Report.Errors));
        Assert.Equal(PiWorkerGate.RequiredCases.Count, result.Report.Cases.Count);
        Assert.False(Directory.Exists(result.Stage), "The private worker installation must be deleted before results are published.");
    }

    internal static void AssertObservedCase(SuiteResult result, NodeCase nodeCase)
    {
        var matching = result.Report.Cases.Where(item => item.Name == nodeCase.Name).ToArray();
        Assert.True(matching.Length == 1, $"Expected one observed Node result for '{nodeCase.Name}', found {matching.Length}. " +
            (result.Report.Cases.Count == 0 ? string.Join(Environment.NewLine, result.Report.Errors.Take(2)) : "Check the suite inventory result."));
        var row = matching[0];
        var expected = nodeCase.WindowsExclusion ? "skipped" : "passed";
        Assert.True(row.Status == expected, $"Node case '{row.Name}' was {row.Status}; expected {expected}. {row.Detail}");
    }

    public sealed class SuiteFixture
    {
        internal Lazy<Task<SuiteResult>> Run { get; } = new(() =>
            PiWorkerGate.InStagedWorker(PiWorkerGate.CandidateSource(), RunInStage));

        private static async Task<SuiteResult> RunInStage(string stage)
        {
            var prerequisites = await PiWorkerGate.CheckPrerequisites(stage);
            if (prerequisites.Count != 0) return new(stage, new([], prerequisites));
            var cache = PiWorkerGate.CacheDirectory();
            var install = await PiWorkerGate.RunOfflineInstall(stage, cache);
            var errors = PiWorkerGate.ValidateOfflineInstall(install);
            if (errors.Count != 0) return new(stage, new([], [..errors, $"npm cache used: {cache}"]));
            return new(stage, await PiWorkerGate.RunCandidateTests(stage, OperatingSystem.IsWindows()));
        }
    }

    internal sealed record SuiteResult(string Stage, PiWorkerGate.CandidateRun Report);

    // xUnit abbreviates long string arguments. Serialize a case value so the test
    // identity can show the full Node name and label observed exclusions explicitly.
    public sealed class NodeCase : IXunitSerializable
    {
        public NodeCase() { }
        internal NodeCase(string name, bool windowsExclusion) => (Name, WindowsExclusion) = (name, windowsExclusion);
        internal string Name { get; private set; } = "";
        internal bool WindowsExclusion { get; private set; }
        public void Serialize(IXunitSerializationInfo info)
        {
            info.AddValue(nameof(Name), Name);
            info.AddValue(nameof(WindowsExclusion), WindowsExclusion);
        }
        public void Deserialize(IXunitSerializationInfo info)
        {
            Name = info.GetValue<string>(nameof(Name));
            WindowsExclusion = info.GetValue<bool>(nameof(WindowsExclusion));
        }
        public override string ToString() => WindowsExclusion ? $"Windows exclusion: {Name}" : Name;
    }
}
