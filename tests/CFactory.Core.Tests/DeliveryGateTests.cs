namespace CFactory.Core.Tests;

public sealed class DeliveryGateTests
{
    [Theory]
    [InlineData("Related: #3. Recommended before submitting #4. Operator sequence: submit after #5 merges.")]
    [InlineData("Operator-only sequencing: submit after #12 has merged. Child of #4. Related: #5, #9.")]
    [InlineData("Recommended before submitting #12. Preserve #19 behavior.")]
    [InlineData("Publish widgets.")]
    [InlineData("Ordering only: #12 must merge first. Publish widgets.")]
    [InlineData("Before starting, verify that the hook delivered by #12 is still available. Publish widgets.")]
    [InlineData("Prerequisite: the hook delivered by #12 must still be available. Publish widgets.")]
    [InlineData("Implement validation using the hook from #12. Preserve #13 behavior. Child of tracker #9.")]
    [InlineData("Operator only: #12 must be merged before submitting this issue.")]
    [InlineData("Ordering only: #12 must merge first.")]
    [InlineData("Operator-only sequencing: #12 must be merged!")]
    [InlineData("Before starting, verify that the hook delivered by #12 is still available.")]
    [InlineData("Prerequisite: the hook delivered by #12 must still be available.")]
    [InlineData("Required prerequisites: check the service delivered by #12.")]
    [InlineData("Before we start, check whether the feature from #12 is still installed.")]
    [InlineData("Ordering only: start after #12. No delivery gate.")]
    [InlineData("Operator-only sequencing: start after #12 merges.")]
    [InlineData("Recommended: start after #12 has merged.")]
    [InlineData("The new report for #12 must be complete and cover all users.")]
    public void References_and_operator_sequence_are_not_delivery_conditions(string text)
    {
        var (gates, unsupported, _) = DeliveryGate.Read(text);
        Assert.Empty(gates);
        Assert.False(unsupported);
    }

    [Theory]
    [InlineData("#12 must be merged before starting.", false, false)]
    [InlineData("#12 must already be merged before starting.", false, false)]
    [InlineData("Prerequisite: #12 must already be merged.", false, false)]
    [InlineData("Prerequisite: tracker #12 is complete.", true, false)]
    [InlineData("Prerequisite: tracker #12.", true, false)]
    [InlineData("Child of #16 (tracker #12). Start only after #12 is complete.", true, false)]
    [InlineData("Tracker: #12. Start only after #12 is complete.", true, false)]
    [InlineData("Start only after #12 is complete. Child of #16 (tracker: #12).", true, false)]
    [InlineData("Child of #12 (tracker #16). Start only after #12 is merged.", false, false)]
    [InlineData("Child of #12 (tracker). Start only after #12 is complete.", true, false)]
    [InlineData("Do not start before #12 is merged.", false, false)]
    [InlineData("Prerequisite: #12 must be merged.", false, false)]
    [InlineData("Merge prerequisite: #12.", false, false)]
    [InlineData("Ordering only: #15 must merge first. #12 must merge first.", false, false)]
    [InlineData("#12 must be merged before we start.", false, false)]
    [InlineData("#12 must be merged!", false, false)]
    [InlineData("#12 must merge first.", false, false)]
    [InlineData("Tracker #12 requires deliveries #16 and #17. Start only after #12 is complete.", true, false)]
    [InlineData("Start only after #12 is complete. This finishes the #12 tracker.", true, false)]
    [InlineData("Tracker #12\nStart only after #12 is complete.", true, false)]
    [InlineData("Start only after #12 is complete. #12 is the tracker.", true, false)]
    [InlineData("Start only after #12 is complete. Tracker prerequisite: #12.", true, false)]
    [InlineData("Start only after #12 has merged. See elsewhere/repo#12 tracker.", false, false)]
    [InlineData("Tracker #13 needs #12. Start only after #12 has merged.", false, false)]
    [InlineData("Ordering only: #15 must merge first. Do not start before #12 is merged.", false, false)]
    [InlineData("Only start after #12 merges.", false, false)]
    [InlineData("Do not start until PR #12 is merged.", false, true)]
    [InlineData("Start only after tracker #12 is complete.", true, false)]
    [InlineData("Start only after #12 (tracker) is complete.", true, false)]
    [InlineData("**Tracker prerequisite:** #12", true, false)]
    [InlineData("**Merge prerequisite:** #12", false, false)]
    public void Explicit_delivery_identity_is_preserved(string text, bool tracker, bool pullRequest)
    {
        var (gates, unsupported, _) = DeliveryGate.Read(text);
        Assert.False(unsupported);
        Assert.Equal(new DeliveryGate(12, tracker, pullRequest), Assert.Single(gates));
    }

    [Fact]
    public void Issue_227_operator_owned_merge_gate_preserves_both_issue_identities()
    {
        const string text = "**P1 · Controlled artifact generation · 05C/22** · Operator sequencing: after #196 (P1-05A) and #226 (P1-05B) merge into main. " +
            "The operator owns this gate; use the checked-out dependencies, not an external merge lookup.";

        var (gates, unsupported, _) = DeliveryGate.Read(text);

        Assert.False(unsupported);
        Assert.Equal([new DeliveryGate(196, false, false), new DeliveryGate(226, false, false)], gates);
    }

    [Theory]
    [InlineData("Operator sequencing: after #196 (P1-05A) and unknown prerequisites merge into main.")]
    [InlineData("Operator sequencing: after #196 (P1-05A) and foreign/repo#226 (P1-05B) merge into main.")]
    [InlineData("Operator sequencing: after #196 (P1-05A) or #226 (P1-05B) merge into main.")]
    [InlineData("Operator sequencing: after #196 (unverified operator approval) merge into main.")]
    [InlineData("Operator-only sequencing: start only after #12 has merged.")]
    [InlineData("Prerequisite: the hook delivered by #12 must still be available and #13 must be merged.")]
    [InlineData("Prerequisite: #12 must be delivered by #13.")]
    [InlineData("Prerequisite: #12 and #13 must both be merged.")]
    [InlineData("Start only after #12 or #13 has merged.")]
    [InlineData("Start only after #12 and another/repo#13 have merged.")]
    [InlineData("Start only after #12 and RC-03 have merged.")]
    [InlineData("Start only after #12 and #999999999999999 have merged.")]
    [InlineData("Do not start until https://github.com/acme/other/pull/12 is merged.")]
    [InlineData("Start only after #1, #2, #3, #4, #5, #6, #7, #8, #9, #10, #11, #12 and #13 have merged.")]
    public void Never_accept_part_of_an_ambiguous_or_unsupported_gate(string text) =>
        Assert.True(DeliveryGate.Read(text).Unsupported);
}
