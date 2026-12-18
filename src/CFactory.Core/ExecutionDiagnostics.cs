using System.Text;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Lossy display of one rejected pass. Never used to select, authorize or retry a test.</summary>
internal static class ExecutionDiagnostics
{
    internal const int Limit = 3200;
    private static readonly Regex Sensitive = new(
        @"password|passwd|secret|token|credential|api[-_ ]?key|authorization|bearer|connectionstring|gh[pousr]_|github_pat_|sk-|[a-z0-9]{40,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Values go into an encoded JSON data block in prompts. Do not copy arbitrary logs, command
    // lines, paths or opaque argument strings into the projection, even if a test name contains them.
    internal static string Label(string? value, bool relative = false)
    {
        if (string.IsNullOrEmpty(value)) return "unknown";
        if (value.Length > 180 || Sensitive.IsMatch(value) || value.Contains("..", StringComparison.Ordinal) ||
            value.StartsWith('/') || value.Contains(":/", StringComparison.Ordinal) || value.Contains("--", StringComparison.Ordinal) ||
            value.Any(c => !char.IsLetterOrDigit(c) && !" ._+(),:[]'-\"".Contains(c) && !(relative && c == '/')))
            return "[value omitted]";
        return value;
    }

    private static string Scope(VerifyCommand command)
    {
        var args = command.Args;
        for (var i = 0; i < args.Count; i++)
        {
            var filter = args[i] == "--filter" ? args.ElementAtOrDefault(i + 1) :
                args[i].StartsWith("--filter=", StringComparison.Ordinal) ? args[i][9..] : null;
            if (filter is null) continue;
            const string key = "FullyQualifiedName";
            return filter.StartsWith(key, StringComparison.OrdinalIgnoreCase) && filter.Length > key.Length + 1 &&
                filter[key.Length] is '=' or '~' && filter[(key.Length + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_')
                ? "configured filter " + filter[..(key.Length + 1)] + Label(filter[(key.Length + 1)..])
                : "configured filter [expression omitted]";
        }
        return args.Any(a => a is "--settings" or "-s" || a.StartsWith("--settings=", StringComparison.Ordinal))
            ? "configured runsettings" : "configured command";
    }

    internal static string Explain(RunContext context, TaskEvidence evidence, string? candidate,
        IReadOnlyList<IAttemptCheck> checks, AttemptFeedback failure, string? reportCommand)
    {
        var reports = context.TaskTestEvidence.AsEnumerable();
        if (failure.FailedSelection is { } failed) reports = reports.Append(failed);
        var sources = reports.ToArray();
        var configured = checks.OfType<VerifyCommandCheck>().Select(c => c.Command)
            .Concat(checks.OfType<TestImpactCheck>().Where(c => !c.UsesImpactSelection).SelectMany(c => c.ConfiguredCommands)).ToArray();
        string Describe(string name, bool selected) => Label(name) + " (" + (selected ? "impact selection" :
            configured.FirstOrDefault(c => c.Name == name) is { } command ? Scope(command) : "scope unavailable") + ")";
        var observed = sources.SelectMany(s => s.Results.Select(r => (Source: s, Row: r))).ToArray();
        var failedRow = observed.Where(p => p.Row.Outcome == SelectedTestOutcome.Failed).Select(p => p.Row)
            .OrderBy(r => r.Project, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal)
            .ThenBy(r => r.TestName, StringComparer.Ordinal).FirstOrDefault();
        var gap = failure.RejectedProof;
        var request = evidence.RequiredCases?.FirstOrDefault(c => c.Method == failedRow?.Method && c.Project == failedRow.Project)
            ?? evidence.RequiredCases?.FirstOrDefault();
        var method = gap is null ? request?.Method ?? evidence.RequiredTests?.FirstOrDefault() ?? failedRow?.Method : gap.Method;
        var project = gap is null ? request?.Project ?? failedRow?.Project : gap.Project;
        var exact = gap is null ? request?.CaseName : gap.CaseName;
        var fixture = gap is null ? evidence.FixtureFiles?.FirstOrDefault() : gap.Fixture;
        var members = gap?.Members?.ToHashSet(StringComparer.Ordinal);
        bool Related(string name) => name == method || members?.Contains(name) == true ||
            gap?.FixtureTypes?.Any(t => name.StartsWith(t + ".", StringComparison.Ordinal)) == true;
        bool AlsoRequested(SelectedTestActual r) => evidence.RequiredCases?.Any(c => c.Project == r.Project &&
            c.Method == r.Method && (c.CaseName is null || c.CaseName == r.TestName)) == true || evidence.RequiredTests?.Contains(r.Method) == true;
        string? Mismatch(SelectedTestActual r)
        {
            if (r.Project is null) return "unattributed producer";
            if (!Related(r.Method)) return AlsoRequested(r) ? null : "outside this obligation";
            if (project is not null && r.Project != project || gap?.Binary is { } dll && r.CodeBase != dll) return "wrong producer";
            if (r.Method == method && exact is not null && exact != r.TestName) return "exact-case mismatch";
            return null;
        }
        var focus = observed.Where(p => p.Row.Method == method && Mismatch(p.Row) is null).ToArray();
        var output = new StringBuilder();
        var omitted = 0;
        void Add(string line)
        {
            if (output.Length + line.Length + 1 > Limit - 64) { omitted++; return; }
            output.Append(line).Append('\n');
        }
        Add($"Rejected verification; candidate {TaskGateObservation.Identity(candidate) ?? "unknown"}, attempt {failure.Attempt}. Historical excerpt only.");
        Add("Requested:" + (fixture is null ? "" : " fixture " + Label(fixture, true)) + (project is null ? "" : " project " + Label(project, true)) +
            (method is null ? "" : " method " + Label(method)) + (exact is null ? "" : " exact case " + Label(exact)));
        var reason = failure.Reason switch
        {
            "untrusted-test-results" => failure.Details,
            "check-unavailable" => "reporting capability unavailable",
            "timeout" => "command timed out; execution unproved",
            "exit-code" when failedRow is not null && failure.FailedSelection?.Scope == TestImpactCheck.SelectionScope => "Selected test failed",
            "exit-code" or "failed-test-result" when failedRow is not null || failure.FailedCases?.Count > 0 => "test failed",
            "exit-code" => "command failed; exit code alone does not establish a test failure",
            _ when gap?.Problem is { } problem => problem,
            _ when focus.Length == 0 => "required result not observed",
            _ when focus.Any(p => p.Row.Outcome == SelectedTestOutcome.VerificationError) => "ambiguous duplicate result",
            _ when focus.Any(p => p.Row.Outcome == SelectedTestOutcome.Skipped) => "skipped",
            _ => "required proof not established"
        };
        Add("Reason: " + reason + ".");
        if (failure.Routing?.Stop == true) Add("Operator: inspect the required scope and reporting before resuming for fresh checks.");
        if (failure.Reason == "check-unavailable")
            foreach (var check in configured) Add("Configured: " + Describe(check.Name, false) + "; no authoritative report.");
        if (reportCommand == "test-impact" && checks.OfType<TestImpactCheck>().FirstOrDefault(c => c.UsesImpactSelection) is { } impact)
            Add("Check: " + Describe(impact.CommandName, true));
        else if (reportCommand is not null) Add("Check: " + Describe(reportCommand, false));
        else if (failure.Reason is "exit-code" or "timeout" or "failed-test-result")
            Add("Check: " + Describe(failure.Source, failure.FailedSelection?.Scope == TestImpactCheck.SelectionScope));
        if (focus.Length == 0 && method is not null && failure.Reason == "missing-required-result") Add(Label(method) + ": matching result not observed.");
        if (failure.Reason is "exit-code" or "failed-test-result")
        {
            var fragments = FailureExcerpt.Lines(failure.Details).ToArray();
            foreach (var fragment in fragments) Add(fragment);
            if (fragments.Length == 0 && Regex.Match(failure.Details, @"\b(?:CS|FS|BC|MSB|CA|RZ)\d{3,6}\b") is { Success: true } code)
                Add("Compiler/build diagnostic: " + code.Value);
        }
        if (failedRow is null && failure.FailedCases is { Count: > 0 } names)
            Add("Runner reported failed (producer unconfirmed): " + Label(names[0]));

        // Show the closest rows before unrelated command summaries; retain a fixture sibling even
        // when a theory has many rows. A nonmatching pass is never displayed as accepted proof.
        var relevant = observed.Where(p => Related(p.Row.Method) || AlsoRequested(p.Row) || p.Row.Outcome == SelectedTestOutcome.Failed)
            .OrderBy(p => p.Row.Method == method && Mismatch(p.Row) is null && p.Row.Outcome != SelectedTestOutcome.Passed ? 0 :
                p.Row.Method == method ? 1 : Related(p.Row.Method) ? 2 : p.Row.Outcome == SelectedTestOutcome.Failed ? 3 : 4)
            .ThenBy(p => p.Row.Method, StringComparer.Ordinal).ThenBy(p => p.Row.TestName, StringComparer.Ordinal)
            .ThenBy(p => p.Source.Command, StringComparer.Ordinal).ThenBy(p => p.Row.Outcome)
            .ThenBy(p => p.Row.Project, StringComparer.Ordinal).ThenBy(p => p.Row.CodeBase, StringComparer.Ordinal).ToArray();
        var groups = relevant.GroupBy(p => p.Row.Method).ToArray();
        foreach (var (source, row) in groups.Select(g => g.First()).Concat(groups.SelectMany(g => g.Skip(1))))
        {
            if (output.Length > Limit - 128) { omitted++; continue; }
            var outcome = row.Outcome == SelectedTestOutcome.VerificationError ? "ambiguous duplicate" : row.Outcome.ToString();
            var mismatch = Mismatch(row);
            Add(Describe(source.Command, source.Scope == TestImpactCheck.SelectionScope) + ": " + Label(row.Method) +
                (row.Method == row.TestName ? "" : " / " + Label(row.TestName)) + " — " + outcome +
                (mismatch is null ? "" : $"; not counted: {mismatch} ({Label(row.Project, true)})"));
        }
        foreach (var source in sources.Where(s => !relevant.Any(p => ReferenceEquals(p.Source, s))).OrderBy(s => s.Command, StringComparer.Ordinal))
            Add(Describe(source.Command, source.Scope == TestImpactCheck.SelectionScope) + ": no matching result observed.");
        omitted += observed.Length - relevant.Length;
        if (omitted > 0) output.Append($"Other rows or entries omitted: {omitted}.");
        return output.ToString().TrimEnd();
    }
}
