using System.Text.Json;
using CFactory.Core.TestImpact;

namespace CFactory.Core;

/// <summary>Ownership of a rejected check, independent of the model's diagnosis or proposed fix.</summary>
public sealed record VerificationRoute(string Kind, string Obligation, bool Stop, string? Fingerprint = null)
{
    internal const string Checkpoint = "verification-evidence";
    internal const string Factory = "factory-evidence";
    internal const string Unresolved = "unresolved-evidence";
    internal const string Candidate = "candidate-defect";

    internal static AttemptFeedback Block(AttemptFeedback failure, string obligation, string cause) => failure with
    {
        Routing = new(Factory, obligation, true),
        RejectedProof = failure.RejectedProof is { } gap ? gap with { Problem = cause } : null,
        Summary = $"Verification blocked for '{obligation}': {cause} Correct the verification configuration or evidence collector, then resume the saved candidate for fresh checks."
    };

    internal static AttemptFeedback Classify(RunContext context, string? candidate, ProofGap gap,
        IReadOnlyList<IAttemptCheck> checks, AttemptFeedback failure)
    {
        if (gap.Method is null && gap.FixtureTypes is not { Length: > 0 }) return Gap(context, candidate, gap, failure);
        var method = gap.Method;
        var rows = context.TaskTestEvidence.SelectMany(e => e.Results).ToArray();
        var matching = rows.Where(r => r.Method == method && (gap.Project is null || r.Project == gap.Project) &&
            (gap.Binary is null || r.CodeBase == gap.Binary) && (gap.CaseName is null || r.TestName == gap.CaseName)).ToArray();
        if (matching.Length > 0)
        {
            // Reconcile independently of the proof reader. Never turn a contradiction into authorization.
            if (matching.All(r => r.Project is not null && r.CodeBase is not null && r.Outcome == SelectedTestOutcome.Passed) &&
                matching.Select(r => r.Project).Distinct().Count() == 1)
                return Block(failure, gap.Obligation, "The proof reader rejected attributable passing results.");
            return Gap(context, candidate, gap, failure);
        }
        if (checks.All(c => Excludes(c, gap)))
            return Block(failure, gap.Obligation, "Every configured test filter excludes the required execution.");
        if (method is null) return Gap(context, candidate, gap, failure);

        // A missing display row is not a missing method. Require a single attributable inventory
        // that actually recognizes this fixture before suggesting a source repair.
        if (gap.Binary is null && gap.Project is not null && !rows.Any(r => r.Method == method && r.Project == gap.Project))
        {
            var dlls = rows.Where(r => r.Project == gap.Project).Select(r => r.CodeBase).Distinct().ToArray();
            if (dlls is [string dll] && AbsentFromFixture(dll, method))
                return failure with { Routing = new(Candidate, gap.Obligation, false),
                    RejectedProof = gap with { Problem = "required method absent from the built fixture" },
                    Summary = $"Required method '{method}' is absent from the built fixture for '{gap.Project}'. Check its declaration and test discovery." };
        }
        return Gap(context, candidate, gap, failure);
    }

    private static bool AbsentFromFixture(string dll, string method)
    {
        try
        {
            var tests = TestImpactInputs.ReadMap([dll], []).Tests;
            var separator = method.LastIndexOf('.');
            return separator > 0 && tests.Any(t => t.FixtureType == method[..separator]) &&
                !tests.Any(t => t.FullyQualifiedName == method);
        }
        catch (StepFailedException) { return false; } // No reliable inventory: do not infer a candidate defect.
    }

    private static bool Excludes(IAttemptCheck check, ProofGap gap) => check switch
    {
        VerifyCommandCheck configured => !configured.CanObserveCases || FilterExcludes(configured.Command, gap),
        TestImpactCheck impact => !impact.UsesImpactSelection && impact.ConfiguredCommands
            .Where(VerifyCommandCheck.ObservesCases).All(c => FilterExcludes(c, gap)),
        _ => false
    };

    // Only prove exclusion for a single simple VSTest FullyQualifiedName expression. Compound,
    // escaped and settings-based filters are not a safe basis for a terminal diagnosis.
    private static bool FilterExcludes(VerifyCommand command, ProofGap gap)
    {
        var filters = command.Args.Select((a, i) => a == "--filter" ? command.Args.ElementAtOrDefault(i + 1) :
            a.StartsWith("--filter=", StringComparison.Ordinal) ? a[9..] : null).OfType<string>().ToArray();
        const string key = "FullyQualifiedName";
        if (filters is not [string expression] || !expression.StartsWith(key, StringComparison.OrdinalIgnoreCase) ||
            expression.Length <= key.Length + 1) return false;
        var value = expression[(key.Length + 1)..];
        if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_')) return false;
        if (gap.Method is not { } method)
            return expression[key.Length] == '=' && gap.FixtureTypes is { Length: > 0 } types &&
                !types.Any(t => value.StartsWith(t + ".", StringComparison.OrdinalIgnoreCase));
        return expression[key.Length] switch
        {
            '=' => !method.Equals(value, StringComparison.OrdinalIgnoreCase),
            '~' => !method.Contains(value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    internal AttemptFeedback ApplyLimit(AttemptFeedback failure, IEnumerable<AttemptFeedback> history, bool hasEditBudget)
    {
        var repeated = history.Any(f => f.Routing?.Fingerprint == Fingerprint);
        if (!repeated && hasEditBudget) return failure;
        return failure with
        {
            Routing = this with { Stop = true },
            Summary = failure.Summary + (repeated ? " No progress on the same candidate and evidence." : " No edit budget remains.") +
                " Inspect the required test and reporting scope before resuming the saved candidate."
        };
    }

    internal static AttemptFeedback Gap(RunContext context, string? candidate, ProofGap gap, AttemptFeedback failure)
    {
        // Multiset, not report order. Ignore timings, execution IDs, model and unrelated passing tests.
        var observations = context.TaskTestEvidence.SelectMany(e => e.Results
            .Where(r => gap.Method is null ? r.Project == gap.Project : r.Method == gap.Method)
            .Select(r => JsonSerializer.Serialize(new { e.Scope, r.Project, r.CodeBase, r.Method, r.TestName, r.Outcome })))
            .Order(StringComparer.Ordinal);
        var key = TaskGateObservation.Identity(JsonSerializer.Serialize(new { candidate, gap, observations }));
        return failure with { Routing = new(Unresolved, gap.Obligation, false, key),
            Summary = failure.Summary + " Evidence is inconclusive; inspect the required declaration and case identity without weakening verification." };
    }
}
