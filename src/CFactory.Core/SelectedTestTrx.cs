using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core;

/// <summary>Reads evidence from the TRX belonging to one project invocation. It does not search for result files.</summary>
public static class SelectedTestTrx
{
    public static SelectedTestProjectEvidence Read(string project, IReadOnlyList<SelectedTest> requests, string path) =>
        Read(project, requests, path, captureProducer: false);

    internal static SelectedTestProjectEvidence Read(string project, IReadOnlyList<SelectedTest> requests, string path, bool captureProducer)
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
            var byId = new Dictionary<string, (string Method, string? CodeBase)>(StringComparer.OrdinalIgnoreCase);
            if (definitions is not null)
            {
                foreach (var definition in definitions.Elements(ns + "UnitTest"))
                {
                    var id = Required(definition, "id");
                    var method = Unique(definition, ns + "TestMethod") ?? throw new FormatException("Missing test method.");
                    var className = Required(method, "className").Split(',')[0].Trim();
                    var name = Required(method, "name");
                    if (!byId.TryAdd(id, (className + "." + name, (string?)method.Attribute("codeBase"))))
                        throw new FormatException("Duplicate test definition.");
                }
            }

            var actual = new List<SelectedTestActual>();
            foreach (var result in results.Elements())
            {
                if (result.Name != ns + "UnitTestResult")
                    throw new FormatException("Unsupported TRX result type.");
                if (!byId.TryGetValue(Required(result, "testId"), out var method))
                    throw new FormatException("Result has no test definition.");
                var outcome = Required(result, "outcome") switch
                {
                    "Passed" => SelectedTestOutcome.Passed,
                    "Failed" => SelectedTestOutcome.Failed,
                    "NotExecuted" => SelectedTestOutcome.Skipped,
                    _ => throw new FormatException("Unsupported TRX outcome.")
                };
                actual.Add(new SelectedTestActual(method.Method, Required(result, "testName"), outcome) { CodeBase = captureProducer ? method.CodeBase : null });
            }

            var evidence = requests.Select(request =>
            {
                var group = actual.Where(a => a.Method == request.Method).ToArray();
                var matches = group.Where(a => request.CaseName is null || a.TestName == request.CaseName).ToArray();
                // A method request includes every row; a row request must resolve unambiguously.
                // Even a passing requested row cannot hide a nonpassing sibling in its fallback group.
                var outcome = matches.Length == 0 ? SelectedTestOutcome.NotFound :
                    (request.CaseName is not null && matches.Length != 1) ||
                    group.GroupBy(a => a.TestName, StringComparer.Ordinal).Any(g => g.Count() > 1)
                        ? SelectedTestOutcome.VerificationError :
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

    private static string Required(XElement element, string name)
    {
        var value = (string?)element.Attribute(name);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException($"Missing {name}.");
    }
}
