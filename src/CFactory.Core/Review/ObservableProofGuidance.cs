namespace CFactory.Core;

/// <summary>Shared guidance for evaluating tests offered as evidence.</summary>
internal static class ObservableProofGuidance
{
    internal static bool HasTestGoal(Specification? specification, TaskScope? scope) =>
        scope?.Task.FixRound is null && scope?.Task.Evidence?.IsFinalCommandRepair != true &&
        specification?.Criteria.Any(c => c.Check == CriterionCheck.Test &&
            (scope is not { EvidenceOnly: false } || scope.Task.Criteria.Contains(c.Id, StringComparer.OrdinalIgnoreCase))) == true;

    internal const string TaskCheck =
        "For each in-scope test criterion, trace each required observation (including required cases in How) to an actual assertion. " +
        "Keep required cases distinct from illustrative examples. Try a plausible wrong result on the actual inputs: which assertion would fail? " +
        "For example, symmetric output can hide reversed order, comparing IDs can hide wrong values, and a live expected object can change with the input. " +
        "If a declared type matters, a conversion can mask it. After edits recheck earlier obligations too. " +
        "Consider all suitable tests together. These examples add no requirements; do not demand a particular test technique or exhaustive mutations.";

    public const string Instruction = "When a test is offered as proof of a behavior, identify the behavior claimed, " +
        "what the test observes at the required boundary, and whether its assertion could still pass if that behavior " +
        "were absent. A passing command alone does not establish a specific obligation. Evaluate the proof within the " +
        "assigned criterion and review scope; this does not require adding a test when suitable existing evidence " +
        "proves the behavior or turn a review-only criterion into a test requirement.";
}
