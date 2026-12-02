namespace CFactory.Core;

/// <summary>Shared review policy for first and repair rounds.</summary>
internal static class ReviewRoundGuidance
{
    internal const string First =
        "On the first review, report every blocking problem you can find. Each rejection costs the implementer a full attempt from a limited budget.";

    internal const string Blocking =
        "A must finding must trace to an acceptance criterion, a rule you were given, a recorded specification assumption, or a concrete defect with evidence. " +
        "A recorded assumption is a standard to check, not itself a defect. Hardening against threats or loads the PBI does not state is should.";

    internal const string Repair =
        "First check each earlier must finding against the current code and say in the summary, for each one, whether it is resolved. " +
        "Keep dismissed items identified as dismissed; reporting their status does not reopen them. Review the whole change again. " +
        "A new must is allowed only for a regression introduced since the previous review, or a concrete defect with evidence: " +
        "a broken acceptance criterion, a security problem, data loss or a crash. Provide the regression or concrete evidence supporting a new blocker, including for always-must cases. " +
        "This limit also applies to observations that would have been must findings on the first review, including always-must cases. Report late observations outside these categories as should. " +
        "Never downgrade such a defect because it was noticed late. " +
        "Do not contradict an earlier finding without showing why the earlier finding was wrong.";

    internal static string Build(bool repair) => string.Join(Environment.NewLine,
        First, Blocking, repair ? Repair : "");
}
