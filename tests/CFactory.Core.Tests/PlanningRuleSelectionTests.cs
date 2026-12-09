namespace CFactory.Core.Tests;

public sealed class PlanningRuleSelectionTests
{
    [Fact]
    public void Loader_rejects_unknown_role_with_file_and_preserves_valid_roles()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "good.md"), "---\nkind: coding\nroles: [investigate, replan]\n---\nGood");
            File.WriteAllText(Path.Combine(folder, "bad.md"), "---\nkind: coding\nroles: [investigate, typo]\n---\nBad");
            var loaded = RuleSet.Load(new RulesLocation(folder, true));
            Assert.Equal(new[] { RuleRole.Investigate, RuleRole.Replan }, Assert.Single(loaded.Rules).Roles);
            var problem = Assert.Single(loaded.Problems);
            Assert.EndsWith("bad.md", problem.File);
            Assert.Contains("typo", problem.Reason);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Explicit_targets_still_respect_kind_and_review_paths()
    {
        var coding = RuleParser.Parse("coding", "---\nkind: coding\nroles: [implement, review]\npaths: src/**\n---\nCoding");
        var review = RuleParser.Parse("review", "---\nkind: review\nroles: [implement, review]\npaths: src/**\n---\nReview");
        var rules = new RuleSet([review, coding], []);
        Assert.Equal(new[] { "coding" }, rules.ForImplement("r").Select(r => r.Id));
        Assert.Empty(rules.ForReview("r", ["docs/a"]));
        Assert.Equal(new[] { "coding", "review" }, rules.ForReview("r", ["src/a"]).Select(r => r.Id));
        Assert.Empty(rules.ForInvestigate("r", ["src/a"]));
        Assert.Empty(rules.ForReplan("r", ["src/a"]));
    }

    private static string[] Selections(RuleSet rules) =>
        (from repo in new[] { "included", "excluded" }
         from paths in new[] { Array.Empty<string>(), new[] { "src/a" }, new[] { "other/a" } }
         from selection in new[] { rules.ForImplement(repo), rules.ForReview(repo, paths),
             rules.ForInvestigate(repo, paths), rules.ForReplan(repo, paths) }
         select string.Join(",", selection.Select(r => r.Id))).ToArray();

    [Fact]
    public void Selection_and_snapshot_preserve_stage_and_filter_boundaries()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "legacy.md"), "---\nkind: coding\nrepos: included\npaths: src/**\n---\nLegacy");
            File.WriteAllText(Path.Combine(folder, "review.md"), "---\nkind: review\nrepos: included\npaths: src/**\n---\nReview");
            File.WriteAllText(Path.Combine(folder, "both.md"), "---\nkind: review\nrepos: included\nroles: [investigate, replan]\n---\nBoth");
            var tagged = Path.Combine(folder, "tagged.md");
            File.WriteAllText(tagged, "---\nkind: coding\nrepos: included\npaths: src/**\nroles: investigate\n---\nTagged");
            var firstSource = RuleSet.Load(new RulesLocation(folder, true));
            var firstSelections = Selections(firstSource);
            var first = RuleSnapshot.Capture(firstSource);
            File.WriteAllText(tagged, "---\nkind: coding\nrepos: included\npaths: src/**\nroles: replan\n---\nTagged");
            var secondSource = RuleSet.Load(new RulesLocation(folder, true));
            var secondSelections = Selections(secondSource);
            var second = RuleSnapshot.Capture(secondSource);
            Assert.NotEqual(first.Revision, second.Revision);
            Directory.Delete(folder, true);
            foreach (var snapshot in new[] { first, second })
            {
                var rules = RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision).Definitions;
                Assert.Equal(snapshot == first ? firstSelections : secondSelections, Selections(rules));
                Assert.Equal(new[] { "legacy" }, rules.ForImplement("included").Select(r => r.Id));
                Assert.Empty(rules.ForReview("included", ["other/a"]));
                Assert.Equal(new[] { "legacy", "review" }, rules.ForReview("included", ["src/a"]).Select(r => r.Id));
                Assert.Equal(new[] { "both" }, rules.ForInvestigate("included", []).Select(r => r.Id));
                Assert.Equal(new[] { "both" }, rules.ForReplan("included", []).Select(r => r.Id));
                Assert.Empty(rules.ForInvestigate("excluded", ["src/a"]));
                Assert.Empty(rules.ForReplan("excluded", ["src/a"]));
                Assert.Equal(new[] { "both" }, rules.ForInvestigate("included", ["other/a"]).Select(r => r.Id));
                Assert.Equal(new[] { "both" }, rules.ForReplan("included", ["other/a"]).Select(r => r.Id));
                Assert.Equal(snapshot == first ? new[] { "both", "tagged" } : new[] { "both" }, rules.ForInvestigate("included", ["src/a"]).Select(r => r.Id));
                Assert.Equal(snapshot == second ? new[] { "both", "tagged" } : new[] { "both" }, rules.ForReplan("included", ["src/a"]).Select(r => r.Id));
            }
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}
