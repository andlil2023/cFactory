using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class SelectedTestTrxTests
{
    private static readonly SelectedTest A = new("one", "Example.Tests.A");
    private static readonly SelectedTest B = new("one", "Example.Tests.B");
    private const string Header = "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">";

    private static string Trx(string results, string definitions) => Header + "<Results>" + results + "</Results><TestDefinitions>" + definitions + "</TestDefinitions></TestRun>";
    private static string Id(string id) => $"00000000-0000-0000-0000-{int.Parse(id):x12}";
    private static string Definition(string id, string method) => $"<UnitTest id=\"{Id(id)}\"><TestMethod className=\"Example.Tests, Assembly\" name=\"{method}\" /></UnitTest>";
    private static string Result(string id, string name, string outcome) => $"<UnitTestResult testId=\"{Id(id)}\" testName=\"{name}\" outcome=\"{outcome}\" />";

    private static SelectedTestProjectEvidence Read(string xml, params SelectedTest[] requests)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, xml);
            return SelectedTestTrx.Read("one", requests, path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void JoinsDefinitionsAndPreservesIndividualOutcomesInPartialSelection()
    {
        var xml = Trx(Result("2", "B", "Failed") + Result("1", "A", "Passed") + Result("3", "C", "NotExecuted"),
            Definition("1", "A") + Definition("2", "B") + Definition("3", "C"));
        var missing = new SelectedTest("one", "Example.Tests.Missing");
        var skipped = new SelectedTest("one", "Example.Tests.C");
        var evidence = Read(xml, A, B, missing, skipped);
        Assert.Equal(new[] { SelectedTestOutcome.Passed, SelectedTestOutcome.Failed, SelectedTestOutcome.NotFound, SelectedTestOutcome.Skipped }, evidence.Tests.Select(t => t.Outcome));
        Assert.Equal(new[] { "Example.Tests.B", "Example.Tests.A", "Example.Tests.C" }, evidence.Actual.Select(a => a.Method));
        Assert.Null(evidence.Error);
        Assert.False(evidence.Satisfied);
        Assert.False(new SelectedTestSelectionEvidence(new[] { evidence }).Satisfied);
    }

    [Fact]
    public void OneMissingRequestAmongPassesBlocksProjectAndSelection()
    {
        var evidence = Read(Trx(Result("1", "A", "Passed"), Definition("1", "A")), A, B);
        Assert.Equal(new[] { SelectedTestOutcome.Passed, SelectedTestOutcome.NotFound }, evidence.Tests.Select(t => t.Outcome));
        Assert.Null(evidence.Error);
        Assert.False(evidence.Satisfied);
        Assert.False(new SelectedTestSelectionEvidence(new[] { evidence }).Satisfied);
    }

    [Fact]
    public void ExactPassingSelectionAndAggregateRequireEveryProject()
    {
        var evidence = Read(Trx(Result("1", "A", "Passed"), Definition("1", "A")), A);
        Assert.True(evidence.Satisfied);
        Assert.True(new SelectedTestSelectionEvidence(new[] { evidence }).Satisfied);
        var other = new SelectedTestProjectEvidence("two", new[] { new SelectedTestEvidence(new SelectedTest("two", A.Method), SelectedTestOutcome.NotFound, Array.Empty<SelectedTestActual>()) }, Array.Empty<SelectedTestActual>(), null);
        Assert.False(new SelectedTestSelectionEvidence(new[] { evidence, other }).Satisfied);
        Assert.False(new SelectedTestSelectionEvidence(Array.Empty<SelectedTestProjectEvidence>()).Satisfied);
    }

    [Fact]
    public void EmptyResultsAreNotFoundButMissingFileIsVerificationError()
    {
        var empty = Read(Trx("", ""), A);
        Assert.Equal(SelectedTestOutcome.NotFound, Assert.Single(empty.Tests).Outcome);
        Assert.Null(empty.Error);
        Assert.False(empty.Satisfied);
        var missing = SelectedTestTrx.Read("one", new[] { A }, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "missing.trx"));
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(missing.Tests).Outcome);
        Assert.NotNull(missing.Error);
        Assert.False(missing.Satisfied);
    }

    [Fact]
    public void OmittedResultsWithZeroCountersAreNotFound()
    {
        var evidence = Read(Header + "<ResultSummary outcome=\"Completed\"><Counters total=\"0\" executed=\"0\" passed=\"0\" failed=\"0\" /></ResultSummary></TestRun>", A);
        Assert.Equal(SelectedTestOutcome.NotFound, Assert.Single(evidence.Tests).Outcome);
        Assert.Empty(evidence.Actual);
        Assert.Null(evidence.Error);
        Assert.False(evidence.Satisfied);
        Assert.False(new SelectedTestSelectionEvidence(new[] { evidence }).Satisfied);
    }

    [Theory]
    [InlineData("<broken")]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\" />")]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"1\" executed=\"1\" /></ResultSummary></TestRun>")]
    [InlineData("<root />")]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results><UnitTestResult testId=\"1\" testName=\"A\" outcome=\"Passed\" /></Results></TestRun>")]
    public void InvalidEvidenceIsVerificationError(string xml)
    {
        var evidence = Read(xml, A);
        Assert.NotNull(evidence.Error);
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(evidence.Tests).Outcome);
        Assert.False(evidence.Satisfied);
    }

    [Theory]
    [InlineData("Results")]
    [InlineData("TestDefinitions")]
    [InlineData("TestMethod")]
    public void Duplicate_TRX_sections_cannot_hide_a_contradictory_outcome_or_identity(string section)
    {
        var valid = Trx(Result("1", "A", "Passed"), Definition("1", "A"));
        var xml = section switch
        {
            "Results" => valid.Replace("</Results>", "</Results><Results>" + Result("1", "A", "Failed") + "</Results>"),
            "TestDefinitions" => valid.Replace("</TestDefinitions>", "</TestDefinitions><TestDefinitions>" + Definition("1", "B") + "</TestDefinitions>"),
            _ => valid.Replace("</UnitTest>", "<TestMethod className=\"Example.Tests\" name=\"B\" /></UnitTest>")
        };
        var evidence = Read(xml, A);
        Assert.NotNull(evidence.Error);
        Assert.Empty(evidence.Actual);
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(evidence.Tests).Outcome);
    }

    [Fact]
    public void Real_xunit_truncated_displays_prove_method_but_not_exact_case()
    {
        // Two rows extracted from a real VSTest xUnit TRX; machine-specific fields removed.
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt");
        var initial = SelectedTestTrx.Read("one", [], path);
        Assert.Null(initial.Error);
        Assert.Equal(2, initial.Actual.Count);
        var first = initial.Actual[0];
        Assert.Equal(first.TestName, initial.Actual[1].TestName);
        Assert.All(initial.Actual, r => Assert.Equal(SelectedTestOutcome.Passed, r.Outcome));
        var method = new SelectedTest("one", first.Method);
        var exact = method with { CaseName = first.TestName };
        Assert.True(SelectedTestTrx.Read("one", [method], path).Satisfied);
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(SelectedTestTrx.Read("one", [exact], path).Tests).Outcome);
        var rows = initial.Actual.Select(r => r with { Project = "one" }).ToArray();
        Assert.Null(TaskExecutionProof.Missing(new TaskEvidence("a", "b", "c") { RequiredTests = [first.Method] }, rows, ""));
        Assert.Null(TaskExecutionProof.Missing(new TaskEvidence("a", "b", "c") { RequiredCases = [method] }, rows, ""));
        Assert.NotNull(TaskExecutionProof.Missing(new TaskEvidence("a", "b", "c") { RequiredCases = [exact] }, rows, ""));
    }

    [Theory]
    [InlineData("Failed", SelectedTestOutcome.Failed)]
    [InlineData("NotExecuted", SelectedTestOutcome.Skipped)]
    public void Shared_display_never_hides_a_nonpassing_sibling(string outcome, SelectedTestOutcome expected)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt");
        var xml = System.Xml.Linq.XDocument.Load(path);
        System.Xml.Linq.XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        xml.Root!.Element(ns + "Results")!.Elements().Last().SetAttributeValue("outcome", outcome);
        var initial = Read(xml.ToString());
        var request = new SelectedTest("one", initial.Actual[0].Method);
        Assert.Equal(expected, Assert.Single(Read(xml.ToString(), request).Tests).Outcome);
        var rows = initial.Actual.Select(r => r with { Project = "one" }).ToArray();
        Assert.NotNull(TaskExecutionProof.Missing(new TaskEvidence("a", "b", "c") { RequiredTests = [request.Method] }, rows, ""));
    }

    [Fact]
    public void Producer_path_aliases_do_not_hide_ambiguous_shared_display()
    {
        var xml = System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt"));
        System.Xml.Linq.XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var definitions = xml.Root!.Element(ns + "TestDefinitions")!.Elements().ToArray();
        var binary = Path.Combine(Path.GetTempPath(), "producer.dll");
        definitions[0].Element(ns + "TestMethod")!.SetAttributeValue("codeBase", binary);
        definitions[1].Element(ns + "TestMethod")!.SetAttributeValue("codeBase", Path.Combine(Path.GetDirectoryName(binary)!, ".", "producer.dll"));
        definitions[1].Element(ns + "Execution")!.Remove();
        var path = Path.GetTempFileName();
        try
        {
            xml.Save(path);
            var evidence = SelectedTestTrx.Read("one", [], path, captureProducer: true);
            Assert.All(evidence.Actual, row => Assert.Equal(SelectedTestOutcome.VerificationError, row.Outcome));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("duplicate-test")]
    [InlineData("duplicate-execution")]
    [InlineData("mismatched-execution")]
    [InlineData("missing-execution")]
    public void Shared_display_requires_unique_joined_execution_identity(string mutation)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt");
        var xml = System.Xml.Linq.XDocument.Load(path);
        System.Xml.Linq.XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var results = xml.Root!.Element(ns + "Results")!.Elements().ToArray();
        var definitions = xml.Root.Element(ns + "TestDefinitions")!.Elements().ToArray();
        switch (mutation)
        {
            case "duplicate-test": results[1].SetAttributeValue("testId", (string?)results[0].Attribute("testId")); break;
            case "duplicate-execution": results[1].SetAttributeValue("executionId", (string?)results[0].Attribute("executionId")); break;
            case "mismatched-execution": definitions[1].Element(ns + "Execution")!.SetAttributeValue("id", Guid.NewGuid()); break;
            default: definitions[1].Element(ns + "Execution")!.Remove(); break;
        }
        var evidence = Read(xml.ToString());
        Assert.True(evidence.Error is not null || evidence.Actual.Any(r => r.Outcome == SelectedTestOutcome.VerificationError));
    }

    [Theory]
    [InlineData("definition-test")]
    [InlineData("result-test")]
    [InlineData("definition-execution")]
    [InlineData("result-execution")]
    [InlineData("matching-test")]
    [InlineData("matching-execution")]
    public void Malformed_guid_identifiers_are_untrusted(string mutation)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt");
        var xml = System.Xml.Linq.XDocument.Load(path);
        System.Xml.Linq.XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var definition = xml.Root!.Element(ns + "TestDefinitions")!.Elements().First();
        var result = xml.Root.Element(ns + "Results")!.Elements().First();
        switch (mutation)
        {
            case "definition-test": definition.SetAttributeValue("id", "not-a-guid"); break;
            case "result-test": result.SetAttributeValue("testId", "not-a-guid"); break;
            case "definition-execution": definition.Element(ns + "Execution")!.SetAttributeValue("id", "not-a-guid"); break;
            case "result-execution": result.SetAttributeValue("executionId", "not-a-guid"); break;
            case "matching-test":
                definition.SetAttributeValue("id", "not-a-guid");
                result.SetAttributeValue("testId", "not-a-guid"); break;
            default:
                definition.Element(ns + "Execution")!.SetAttributeValue("id", "not-a-guid");
                result.SetAttributeValue("executionId", "not-a-guid"); break;
        }
        var evidence = Read(xml.ToString(), A);
        Assert.NotNull(evidence.Error);
        Assert.Empty(evidence.Actual);
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(evidence.Tests).Outcome);
    }

    [Fact]
    public void CaseIdentityMustMatchExactlyAndBeUnambiguous()
    {
        var row = new SelectedTest("one", A.Method, "A(value: 1)");
        var xml = Trx(Result("1", "A(value: 1)", "Passed"), Definition("1", "A"));
        Assert.True(Read(xml, row).Satisfied);
        xml = Trx(Result("1", "A(value: 2)", "Passed"), Definition("1", "A"));
        Assert.Equal(SelectedTestOutcome.NotFound, Assert.Single(Read(xml, row).Tests).Outcome);
        xml = Trx(Result("1", "A(value: 1)", "Passed") + Result("1", "A(value: 1)", "Passed"), Definition("1", "A"));
        Assert.Equal(SelectedTestOutcome.VerificationError, Assert.Single(Read(xml, row).Tests).Outcome);
    }

    [Theory]
    [InlineData("Passed", SelectedTestOutcome.Passed)]
    [InlineData("Failed", SelectedTestOutcome.Failed)]
    [InlineData("NotExecuted", SelectedTestOutcome.Skipped)]
    public void RowFallbackRetainsAllSiblingsAndRequiresWholeGroupToPass(string sibling, SelectedTestOutcome expected)
    {
        var row = new SelectedTest("one", A.Method, "A(value: 1)");
        var xml = Trx(Result("1", "A(value: 1)", "Passed") + Result("2", "A(value: 2)", sibling),
            Definition("1", "A") + Definition("2", "A"));
        var result = Read(xml, row);
        var test = Assert.Single(result.Tests);
        Assert.Equal(expected, test.Outcome);
        Assert.Equal(row, test.Request);
        Assert.Equal(A.Method, test.ExecutedGroup);
        Assert.NotNull(test.FallbackReason);
        Assert.Single(test.Actual);
        Assert.Equal(2, test.GroupActual.Count);
        Assert.Equal(expected == SelectedTestOutcome.Passed, result.Satisfied);
    }

    [Fact]
    public void RejectsRequestsFromAnotherProject()
    {
        var path = Path.GetTempFileName();
        try { Assert.Throws<ArgumentException>(() => SelectedTestTrx.Read("one", new[] { new SelectedTest("two", A.Method) }, path)); }
        finally { File.Delete(path); }
    }
}
