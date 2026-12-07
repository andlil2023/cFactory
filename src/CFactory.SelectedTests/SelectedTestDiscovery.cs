using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Microsoft.TestPlatform.VsTestConsole.TranslationLayer;

namespace CFactory.Core;

/// <summary>Paths and settings of one already built, explicitly targeted project. Reuse these for execution.</summary>
public sealed record SelectedTestDiscoveryTarget(string ProjectPath, string Framework, string AssemblyPath,
    string ConsolePath, string AdapterPath, string RunSettings);

public sealed record DiscoveredSelectedTest(string Method, string DisplayName);
/// <summary>Tests are conservative candidates: display-name matches are included even when their method differs.
/// Only a completed result with no error can be used as preflight evidence.</summary>
public sealed record SelectedTestDiscoveryResult(SelectedTestDiscoveryTarget Target, string Filter,
    IReadOnlyList<DiscoveredSelectedTest> Tests, bool Completed, string? Error);

/// <summary>Structured VSTest discovery only; does not execute test cases or build the project.</summary>
public sealed class SelectedTestDiscovery
{
    public Task<SelectedTestDiscoveryResult> DiscoverAsync(SelectedTestDiscoveryTarget target, string filter) =>
        Task.Run(() => Discover(target, filter));

    private static SelectedTestDiscoveryResult Discover(SelectedTestDiscoveryTarget target, string filter)
    {
        var handler = new Handler(target.AssemblyPath);
        VsTestConsoleWrapper? console = null;
        try
        {
            if (string.IsNullOrWhiteSpace(target.Framework) || string.IsNullOrWhiteSpace(filter))
                throw new ArgumentException("A framework and bounded filter are required.");
            const string operand = "FullyQualifiedName=";
            var terms = filter.Split('|');
            if (terms.Any(t => !t.StartsWith(operand, StringComparison.Ordinal) ||
                t.Length == operand.Length || t[operand.Length..].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_'))))
                throw new ArgumentException("Only bounded fully qualified name equality filters are supported.");
            var names = terms.Select(t => t[operand.Length..]).ToArray();
            console = new VsTestConsoleWrapper(target.ConsolePath);
            console.StartSession();
            console.InitializeExtensions([target.AdapterPath]);
            console.DiscoverTests([target.AssemblyPath], target.RunSettings,
                new TestPlatformOptions { TestCaseFilter = filter }, handler);
            // VSTest discovery may return unfiltered cases even when TestCaseFilter is supplied.
            // Include both identities and display names conservatively: VSTest/xUnit can match
            // either, case-insensitively. A caller must reject any unexpected method identity.
            var matches = handler.Tests.Where(t => names.Any(n =>
                string.Equals(n, t.Method, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n, t.DisplayName, StringComparison.OrdinalIgnoreCase))).ToArray();
            return new(target, filter, matches, handler.Completed && handler.Error is null,
                handler.Error ?? (handler.Completed ? null : "Discovery did not complete."));
        }
        catch (Exception ex)
        {
            return new(target, filter, handler.Tests.ToArray(), false, ex.InnerException is null
                ? ex.Message : $"{ex.Message} {ex.GetBaseException().Message}");
        }
        finally
        {
            if (console is not null) { try { console.EndSession(); } catch { } }
        }
    }

    internal sealed class Handler(string assemblyPath) : ITestDiscoveryEventsHandler2
    {
        public List<DiscoveredSelectedTest> Tests { get; } = [];
        public bool Completed { get; private set; }
        public string? Error { get; private set; }
        public void HandleDiscoveredTests(IEnumerable<TestCase>? discoveredTestCases)
        {
            if (discoveredTestCases is not null)
                Tests.AddRange(discoveredTestCases.Select(t => new DiscoveredSelectedTest(t.FullyQualifiedName, t.DisplayName)));
        }
        public void HandleDiscoveryComplete(DiscoveryCompleteEventArgs discoveryCompleteEventArgs, IEnumerable<TestCase>? lastChunk)
        {
            if (lastChunk is not null) HandleDiscoveredTests(lastChunk);
            if (discoveryCompleteEventArgs.IsAborted) Error ??= "Discovery was aborted.";
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool ContainsSource(IEnumerable<string>? sources) => sources?.Any(source =>
                string.Equals(Path.GetFullPath(source), Path.GetFullPath(assemblyPath), comparison)) == true;
            if (!ContainsSource(discoveryCompleteEventArgs.FullyDiscoveredSources) ||
                ContainsSource(discoveryCompleteEventArgs.PartiallyDiscoveredSources) ||
                ContainsSource(discoveryCompleteEventArgs.NotDiscoveredSources))
                Error ??= "Target assembly discovery was incomplete.";
            Completed = Error is null;
        }
        public void HandleLogMessage(TestMessageLevel level, string? message)
        {
            if (level == TestMessageLevel.Error) Error = message ?? "Discovery error.";
        }
        public void HandleRawMessage(string rawMessage) { }
    }
}
