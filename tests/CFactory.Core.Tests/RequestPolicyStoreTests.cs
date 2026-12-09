using CFactory.Core;
using CFactory.Storage;

namespace CFactory.Core.Tests;

public sealed class RequestPolicyStoreTests
{
    [Fact]
    public async Task Reopening_and_recovering_an_interrupted_run_keeps_pending_intent_and_ordered_selection()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-policy-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, "runs.db");
        try
        {
            long runId;
            RequestPolicyReceipt expected;
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo");
                runId = run.Id;
                await store.SetRunStateAsync(runId, RunState.Running);
                var definition = new Rule("same-id", RuleKind.Review, RuleSeverity.Must, [], [], "first body");
                var snapshot = await store.CaptureRuleSnapshotAsync(runId, RuleSnapshot.Capture(new RuleSet([
                    definition, definition with { Text = "second body" },
                ], [])));
                var execution = await store.AddExecutionAsync(runId, "review:quality#2", "review", "fixture", attempt: 2);
                var selected = new[] { snapshot.Inventory[1], snapshot.Inventory[0], snapshot.Inventory[1] };
                expected = new RequestPolicyReceipt(execution.Id, true, RequestDispatchEvidence.IntentRecorded,
                    snapshot.Revision, selected.Select(r => new RequestRuleReference(r.Position, r.Revision)).ToArray(), "quality", 2);
                await store.SaveRequestPolicyAsync(expected);
                // No runner return was recorded before closing the original store.
            }

            await using var reopened = new SqliteRunStore(database, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.Equal(1, await reopened.FailInterruptedRunsAsync("factory restarted"));
            var row = Assert.Single(await reopened.ListExecutionsAsync(runId));
            Assert.Equal(expected.ExecutionId, row.Id);
            Assert.Equal(ExecutionState.Failed, row.State);
            var receipt = Assert.Single(await reopened.ListRequestPoliciesAsync(runId));
            Assert.Equal(expected.IncludedRules!.ToArray(), receipt.IncludedRules!.ToArray());
            Assert.Equal(expected, receipt with { IncludedRules = expected.IncludedRules });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
