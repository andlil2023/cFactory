using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core;

/// <summary>Reads evidence from the TRX belonging to one project invocation. It does not search for result files.</summary>
public static class SelectedTestTrx
{
    public static SelectedTestProjectEvidence Read(string project, IReadOnlyList<SelectedTest> requests, string path)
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
            var results = root.Element(ns + "Results");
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
            var definitions = root.Element(ns + "TestDefinitions");
            var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (definitions is not null)
            {
                foreach (var definition in definitions.Elements(ns + "UnitTest"))
                {
                    var id = Required(definition, "id");
                    var method = definition.Element(ns + "TestMethod") ?? throw new FormatException("Missing test method.");
                    var className = Required(method, "className").Split(',')[0].Trim();
                    var name = Required(method, "name");
                    if (!byId.TryAdd(id, className + "." + name))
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
                actual.Add(new SelectedTestActual(method, Required(result, "testName"), outcome));
            }

            var evidence = requests.Select(request =>
            {
                var matches = actual.Where(a => a.Method == request.Method &&
                    (request.CaseName is null || a.TestName == request.CaseName)).ToArray();
                // Multiple indistinguishable results cannot prove which individual test ran.
                var outcome = matches.Length switch
                {
                    0 => SelectedTestOutcome.NotFound,
                    1 => matches[0].Outcome,
                    _ => SelectedTestOutcome.VerificationError
                };
                return new SelectedTestEvidence(request, outcome, matches);
            }).ToArray();
            return new SelectedTestProjectEvidence(project, evidence, actual.ToArray(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or FormatException or ArgumentException)
        {
            return new SelectedTestProjectEvidence(project,
                requests.Select(r => new SelectedTestEvidence(r, SelectedTestOutcome.VerificationError, Array.Empty<SelectedTestActual>())).ToArray(),
                Array.Empty<SelectedTestActual>(), ex.Message);
        }
    }

    private static string Required(XElement element, string name)
    {
        var value = (string?)element.Attribute(name);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException($"Missing {name}.");
    }
}
