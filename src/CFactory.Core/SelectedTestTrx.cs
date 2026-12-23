using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core;

/// <summary>Reads evidence from the TRX belonging to one project invocation. It does not search for result files.</summary>
public static class SelectedTestTrx
{
    public static SelectedTestProjectEvidence Read(string project, IReadOnlyList<SelectedTest> requests, string path) =>
        Read(project, requests, path, captureProducer: false);

    internal static SelectedTestProjectEvidence Read(string project, IReadOnlyList<SelectedTest> requests, string path, bool captureProducer, bool singleProducer = false)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Any(r => r.Project != project))
            throw new ArgumentException("All requests must belong to the producing project.", nameof(requests));

        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = XDocument.Load(reader);
            var root = document.Root;
            if (root is null || root.Name.LocalName != "TestRun" ||
                root.Name.NamespaceName != "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
                throw new FormatException("Not a TRX test run.");
            XNamespace ns = root.Name.Namespace;
            var results = Unique(root, ns + "Results");
            if (results is null)
            {
                // VSTest omits Results for a run with no tests. Accept that form only
                // when its counters explicitly confirm that no results were produced.
                var counters = root.Element(ns + "ResultSummary")?.Element(ns + "Counters");
                if ((string?)counters?.Attribute("total") != "0" ||
                    (string?)counters?.Attribute("executed") != "0")
                    throw new FormatException("Missing TRX Results without zero counters.");
                results = new XElement(ns + "Results");
            }
            var definitions = Unique(root, ns + "TestDefinitions");
            var byId = new Dictionary<Guid, (string Method, string? CodeBase, Guid? Execution)>();
            var anchors = new Dictionary<Guid, Guid>();
            if (definitions is not null)
            {
                foreach (var definition in definitions.Elements(ns + "UnitTest"))
                {
                    var id = Identifier(definition, "id");
                    var method = Unique(definition, ns + "TestMethod") ?? throw new FormatException("Missing test method.");
                    var className = Required(method, "className").Split(',')[0].Trim();
                    var name = Required(method, "name");
                    var execution = Unique(definition, ns + "Execution");
                    Guid? executionId = execution is null ? null : Identifier(execution, "id");
                    if (!byId.TryAdd(id, (className + "." + name, (string?)method.Attribute("codeBase"), executionId)))
                        throw new FormatException("Duplicate test definition.");
                    if (executionId is not null && !anchors.TryAdd(executionId.Value, id))
                        throw new FormatException("Duplicate definition execution ID.");
                }
            }

            var parsed = new List<(SelectedTestActual Row, bool MappedExecution)>();
            var resultOwners = new Dictionary<Guid, Guid>();
            foreach (var result in results.Elements())
            {
                if (result.Name != ns + "UnitTestResult")
                    throw new FormatException("Unsupported TRX result type.");
                var testId = Identifier(result, "testId");
                if (!byId.TryGetValue(testId, out var method))
                    throw new FormatException("Result has no test definition.");
                Guid? execution = result.Attribute("executionId") is null ? null : Identifier(result, "executionId");
                if (execution is not null && !resultOwners.TryAdd(execution.Value, testId))
                    throw new FormatException("Invalid or duplicate result execution ID.");
                if (execution is not null && anchors.TryGetValue(execution.Value, out var owner) && owner != testId)
                    throw new FormatException("Result execution belongs to another test definition.");
                var outcome = Required(result, "outcome") switch
                {
                    "Passed" => SelectedTestOutcome.Passed,
                    "Failed" => SelectedTestOutcome.Failed,
                    "NotExecuted" => SelectedTestOutcome.Skipped,
                    _ => throw new FormatException("Unsupported TRX outcome.")
                };
                parsed.Add((new SelectedTestActual(method.Method, Required(result, "testName"), outcome)
                    { CodeBase = captureProducer ? method.CodeBase : null, TestId = testId, ExecutionId = execution }, execution is not null && method.Execution is not null));
            }

            // VSTest records only one Execution on a shared xUnit definition. Require that
            // anchor and corroborate every sibling against the separate TestEntries table.
            var sharedDefinitions = new HashSet<Guid>();
            foreach (var group in parsed.GroupBy(p => p.Row.TestId))
            {
                var anchor = byId[group.Key].Execution;
                if (group.Count() > 1)
                {
                    if (anchor is null) throw new FormatException("Missing shared definition execution anchor.");
                    sharedDefinitions.Add(group.Key);
                }
                if (anchor is not null && group.Any(p => p.Row.ExecutionId is not null) && !resultOwners.ContainsKey(anchor.Value))
                    throw new FormatException("Result execution does not match test definition.");
            }
            var entries = Unique(root, ns + "TestEntries");
            if (entries is not null || sharedDefinitions.Count > 0)
            {
                if (entries is null || resultOwners.Count != parsed.Count)
                    throw new FormatException("Missing TRX execution mapping.");
                foreach (var entry in entries.Elements())
                {
                    if (entry.Name != ns + "TestEntry" || !resultOwners.Remove(Identifier(entry, "executionId"), out var expected) ||
                        expected != Identifier(entry, "testId"))
                        throw new FormatException("Duplicate or inconsistent TRX test entry.");
                }
                if (resultOwners.Count != 0) throw new FormatException("Incomplete TRX test entries.");
            }

            // A shared display can represent distinct xUnit theory rows. Only joined,
            // unique execution IDs establish that these are separate executions.
            var duplicates = parsed.GroupBy(p => (p.Row.Method, p.Row.TestName, CodeBase: singleProducer ? null : Producer(p.Row.CodeBase)))
                .Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.All(p => p.MappedExecution));
            var actual = parsed.Select(p => duplicates.TryGetValue((p.Row.Method, p.Row.TestName, CodeBase: singleProducer ? null : Producer(p.Row.CodeBase)), out var mapped)
                ? p.Row with { CaseAmbiguous = true, Outcome = !mapped && p.Row.Outcome == SelectedTestOutcome.Passed
                    ? SelectedTestOutcome.VerificationError : p.Row.Outcome }
                : sharedDefinitions.Contains(p.Row.TestId) ? p.Row with { CaseAmbiguous = true } : p.Row).ToList();

            var evidence = requests.Select(request =>
            {
                var group = actual.Where(a => a.Method == request.Method).ToArray();
                var matches = group.Where(a => request.CaseName is null || a.TestName == request.CaseName).ToArray();
                // A method request includes every row; a row request must resolve unambiguously.
                // Even a passing requested row cannot hide a nonpassing sibling in its fallback group.
                var outcome = matches.Length == 0 ? SelectedTestOutcome.NotFound :
                    (request.CaseName is not null && (matches.Length != 1 || matches.Any(a => a.CaseAmbiguous))) ||
                    group.Any(a => a.Outcome == SelectedTestOutcome.VerificationError) ? SelectedTestOutcome.VerificationError :
                    group.Any(a => a.Outcome == SelectedTestOutcome.Failed) ? SelectedTestOutcome.Failed :
                    group.Any(a => a.Outcome == SelectedTestOutcome.Skipped) ? SelectedTestOutcome.Skipped :
                    SelectedTestOutcome.Passed;
                return new SelectedTestEvidence(request, outcome, matches)
                {
                    ExecutedGroup = request.CaseName is null ? null : request.Method,
                    FallbackReason = request.CaseName is null ? null : "The pilot addresses methods, not individual xUnit v2 rows.",
                    GroupActual = group
                };
            }).ToArray();
            var times = root.Element(ns + "Times");
            DateTimeOffset? Time(string name) => DateTimeOffset.TryParse((string?)times?.Attribute(name),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var value) ? value : null;
            return new SelectedTestProjectEvidence(project, evidence, actual.ToArray(), null)
                { StartedAt = Time("start"), FinishedAt = Time("finish") };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or FormatException or ArgumentException)
        {
            return new SelectedTestProjectEvidence(project,
                requests.Select(r => new SelectedTestEvidence(r, SelectedTestOutcome.VerificationError, Array.Empty<SelectedTestActual>())).ToArray(),
                Array.Empty<SelectedTestActual>(), ex.Message);
        }
    }

    internal static string? Producer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var normalized = Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : path;
            return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    // Element() silently takes the first sibling, potentially hiding a conflicting outcome or identity.
    private static XElement? Unique(XElement parent, XName name)
    {
        var first = parent.Element(name);
        if (first?.ElementsAfterSelf(name).Any() == true)
            throw new FormatException($"Duplicate TRX {name.LocalName}.");
        return first;
    }

    internal static string ReportProblem(int files) => files == 0
        ? "untrusted or unavailable report: no TRX in the invocation directory; check the results directory and logger"
        : "untrusted or unavailable report: invalid or unreadable TRX; check file access, report structure, test definitions and outcomes";

    private static Guid Identifier(XElement element, string name)
    {
        var value = Required(element, name);
        return Guid.TryParse(value, out var id) && id != Guid.Empty
            ? id : throw new FormatException($"Invalid {name} GUID.");
    }

    private static string Required(XElement element, string name)
    {
        var value = (string?)element.Attribute(name);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException($"Missing {name}.");
    }
}
