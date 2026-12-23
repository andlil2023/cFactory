using System.Text.Json;
using CFactory.Core.TestImpact;

namespace CFactory.Core;

/// <summary>Private result directory for one authoritative configured test invocation. Never scans the candidate for old TRX.</summary>
internal sealed class TaskCommandReport : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cf-configured-task-tests-");
    internal string Path => directory.FullName;
    internal static TaskCommandReport Create() => new();

    internal IReadOnlyList<string> Arguments(VerifyCommand command) =>
        [.. command.Args, "--results-directory", Path, "--logger", "trx;LogFilePrefix=cf-task"];

    internal TaskTestVerificationEvidence ReadFinal(RunContext context, string command) =>
        Read(context, command, captureImage: true, final: true);

    private TaskTestVerificationEvidence Read(RunContext context, string command, bool captureImage, bool final = false)
    {
        var reports = directory.GetFiles("*.trx", SearchOption.TopDirectoryOnly)
            .Select(f => SelectedTestTrx.Read(command, [], f.FullName, captureProducer: true)).ToArray();
        if (reports.Length == 0 || reports.Any(p => p.Error is not null))
            throw new StepFailedException(command, "Configured test command did not produce trustworthy task results. " +
                reports.FirstOrDefault(p => p.Error is not null)?.Error, failureKind: "tool failure")
                { UntrustedTestResults = true, ReportProblem = SelectedTestTrx.ReportProblem(reports.Length) };
        // Distinct target binaries may legitimately report the same tests. Within one producer,
        // however, repeated displays or identifiers across files cannot prove independent runs.
        var indexedRows = reports.SelectMany((report, index) => report.Actual.Select(row => (Row: row, Report: index, Producer: SelectedTestTrx.Producer(row.CodeBase)))).ToArray();
        static bool CrossReport<TKey>(IEnumerable<((TKey Key, string? Producer) Identity, int Report)> entries) =>
            entries.GroupBy(e => e.Identity).Any(g => g.Select(e => e.Report).Distinct().Skip(1).Any());
        if (CrossReport(indexedRows.Select(x => ((Key: (x.Row.Method, x.Row.TestName), Producer: x.Producer), x.Report))) ||
            CrossReport(indexedRows.Select(x => ((Key: x.Row.TestId, Producer: x.Producer), x.Report))) ||
            CrossReport(indexedRows.Where(x => x.Row.ExecutionId is not null)
                .Select(x => ((Key: x.Row.ExecutionId!.Value, Producer: x.Producer), x.Report))))
            throw new StepFailedException(command, "Configured test command produced conflicting results across TRX reports.", failureKind: "tool failure")
                { UntrustedTestResults = true, ReportProblem = "untrusted report: duplicate test display or execution across TRX reports" };
        var projects = RepositoryAssemblies.Resolve(context.WorkingDirectory, []).ProjectAssemblyNames;
        var producers = reports.SelectMany(p => p.Actual).Select(r => r.CodeBase).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToDictionary(p => p,
                p =>
                {
                    var project = TaskExecutionProof.ProjectForBinary(projects, context.WorkingDirectory, p);
                    return (Project: project, Image: project is null || !captureImage ? null :
                        final || context.Scope?.ObserveReviewResults == true ? TaskExecutionProof.ImageHash(p) : TaskExecutionProof.FixtureImage(context, p));
                }, StringComparer.Ordinal);
        var rows = reports.SelectMany(p => p.Actual).Select(r => r with
        {
            Project = r.CodeBase is { } binary ? producers[binary].Project : null,
            FixtureImage = r.CodeBase is { } dll ? producers[dll].Image : null
        }).ToArray();
        return new(command, "configured test command", [], rows);
    }

    internal async Task<AttemptFeedback?> ObserveAsync(RunContext context, string command, AttemptInfo attempt, IAttemptServices services)
    {
        var evidence = Read(context, command, captureImage: true);
        var rows = evidence.Results;
        context.TaskTestEvidence.Add(evidence);
        await services.WriteAsync("task-test-evidence", JsonSerializer.Serialize(evidence, TaskTestVerificationEvidence.Json));
        return rows.Any(r => r.Outcome == SelectedTestOutcome.Failed)
            ? AttemptFeedback.Create(attempt.Number, command, "failed-test-result", "The configured command reported a failed test despite exiting successfully.",
                string.Join("\n", rows.Where(r => r.Outcome == SelectedTestOutcome.Failed).Select(r => r.TestName).Take(20)), [])
                with { Routing = new(VerificationRoute.Candidate, command, false) }
            : null;
    }

    // A nonzero command has already failed. Its private report may explain an assertion,
    // but must never enter TaskTestEvidence or change the exit-code decision.
    internal TaskTestVerificationEvidence? FailureExcerpt(RunContext context, string command)
    {
        try { return Read(context, command, captureImage: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or StepFailedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        try { directory.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
