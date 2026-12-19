namespace CFactory.Core;

/// <summary>Shared guidance for evaluating tests offered as evidence.</summary>
internal static class ObservableProofGuidance
{
    public const string Instruction = "When a test is offered as proof of a behavior, identify the behavior claimed, " +
        "what the test observes at the required boundary, and whether its assertion could still pass if that behavior " +
        "were absent. A passing command alone does not establish a specific obligation. Evaluate the proof within the " +
        "assigned criterion and review scope; this does not require adding a test when suitable existing evidence " +
        "proves the behavior or turn a review-only criterion into a test requirement.";
}
