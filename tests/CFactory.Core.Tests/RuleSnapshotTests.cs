using System.Security.Cryptography;
using System.Text;

namespace CFactory.Core.Tests;

public sealed class RuleSnapshotTests
{
    private static Rule Sample => new("sub/accent", RuleKind.Review, RuleSeverity.Should,
        ["Zulu", "alpha"], ["tests/**", "src/**"], "Use \"café\".\nKeep \\ and 📌.");

    [Fact]
    public void V1_has_fixed_bytes_and_restores_every_field()
    {
        var rule = Sample;
        var snapshot = RuleSnapshot.Capture(new RuleSet([rule], []));
        var expectedBytes = """{"version":1,"rules":[{"id":"sub/accent","kind":"review","severity":"should","repos":["Zulu","alpha"],"paths":["tests/**","src/**"],"text":"Use \u0022caf\u00E9\u0022.\u000AKeep \u005C and \uD83D\uDCCC."}]}"""u8.ToArray();
        var expectedRevision = Convert.ToHexString(SHA256.HashData(expectedBytes));

        Assert.Equal(expectedBytes, Encoding.UTF8.GetBytes(snapshot.Payload));
        Assert.Equal(expectedRevision, snapshot.Revision);

        var restored = RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision);
        Assert.Equal(expectedRevision, Assert.Single(restored.Inventory).Revision);
        Assert.Empty(restored.Definitions.Problems);
        var actual = Assert.Single(restored.Definitions.Rules);
        Assert.Equal(rule.Id, actual.Id);
        Assert.Equal(rule.Kind, actual.Kind);
        Assert.Equal(rule.Severity, actual.Severity);
        Assert.Equal(rule.Repos.AsEnumerable(), actual.Repos.AsEnumerable());
        Assert.Equal(rule.Paths.AsEnumerable(), actual.Paths.AsEnumerable());
        Assert.Equal(rule.Text, actual.Text);
    }

    [Fact]
    public void A_parsed_rule_id_with_an_unpaired_surrogate_round_trips()
    {
        var rule = RuleParser.Parse("policy\uD800", "---\nkind: coding\n---\nFollow policy.\n");
        var snapshot = RuleSnapshot.Capture(new RuleSet([rule], []));

        var restored = RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision);

        Assert.Equal(rule.Id, Assert.Single(restored.Definitions.Rules).Id);
        Assert.Equal(snapshot.Revision, restored.Revision);
    }

    [Fact]
    public void Different_folder_roots_and_enumeration_orders_have_the_same_capture()
    {
        var temp = Path.Combine(Path.GetTempPath(), "cfactory-snapshot-" + Guid.NewGuid().ToString("N"));
        var firstRoot = Path.Combine(temp, "first");
        var secondRoot = Path.Combine(temp, "second");
        const string review = "---\nkind: review\nseverity: should\nrepos: Foreign\npaths: src/**\n---\nLook.\n";
        try
        {
            Write(firstRoot, "sub/review.md", review);
            Write(firstRoot, "Zulu.md", "---\nkind: coding\n---\nUse café.\n");
            var original = RuleSet.Load(new RulesLocation(firstRoot, true));
            Directory.Move(firstRoot, secondRoot);
            var moved = RuleSet.Load(new RulesLocation(secondRoot, true));
            // Reverse one input explicitly: moving a directory need not change its enumeration order.
            var first = RuleSnapshot.Capture(original);
            var second = RuleSnapshot.Capture(moved);
            var reordered = RuleSnapshot.Capture(original with { Rules = original.Rules.Reverse().ToArray() });

            Assert.Equal(new[] { "Zulu", "sub/review" }, first.Definitions.Rules.Select(r => r.Id));
            Assert.Equal(first.Payload, second.Payload);
            Assert.Equal(first.Revision, second.Revision);
            Assert.Equal(first.Payload, reordered.Payload);
            Assert.Equal(first.Revision, reordered.Revision);
            Assert.Equal(first.Inventory.AsEnumerable(), second.Inventory.AsEnumerable());
            Assert.Equal(first.Inventory.AsEnumerable(), reordered.Inventory.AsEnumerable());
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("id")]
    [InlineData("text")]
    [InlineData("repos")]
    [InlineData("paths")]
    [InlineData("kind")]
    [InlineData("severity")]
    [InlineData("role-target")]
    public void Every_definition_field_contributes_to_the_revision(string field)
    {
        var rule = field == "role-target" ? Sample with { Roles = [RuleRole.Investigate] } : Sample;
        var changed = field switch
        {
            "id" => rule with { Id = "another" },
            "text" => rule with { Text = rule.Text + " More." },
            "repos" => rule with { Repos = ["other"] },
            "paths" => rule with { Paths = ["docs/**"] },
            "kind" => rule with { Kind = RuleKind.Coding },
            "severity" => rule with { Severity = RuleSeverity.Must },
            "role-target" => rule with { Roles = [RuleRole.Replan] },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var original = RuleSnapshot.Capture(new RuleSet([rule], []));
        var modified = RuleSnapshot.Capture(new RuleSet([changed], []));

        Assert.NotEqual(original.Revision, modified.Revision);
        Assert.NotEqual(Assert.Single(original.Inventory).Revision, Assert.Single(modified.Inventory).Revision);
    }

    [Fact]
    public void Adding_and_editing_a_tied_tagged_rule_does_not_change_the_legacy_definition_revision()
    {
        var legacy = new Rule("same", RuleKind.Coding, RuleSeverity.Must, [], [], "Shared guidance.");
        var tagged = legacy with { Roles = [RuleRole.Investigate] };
        var original = RuleSnapshot.Capture(new RuleSet([legacy], []));
        var mixed = RuleSnapshot.Capture(new RuleSet([tagged, legacy], []));
        var edited = RuleSnapshot.Capture(new RuleSet([tagged with { Text = "New guidance." }, legacy], []));
        const string expectedV2 = """{"version":2,"rules":[{"id":"same","kind":"coding","severity":"must","repos":[],"paths":[],"roles":["investigate"],"text":"Shared guidance."},{"id":"same","kind":"coding","severity":"must","repos":[],"paths":[],"text":"Shared guidance."}]}""";
        var v2Revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedV2)));

        Assert.Equal(expectedV2, mixed.Payload);
        Assert.Equal(v2Revision, mixed.Revision);
        Assert.NotEqual(original.Revision, mixed.Revision);
        Assert.NotEqual(mixed.Revision, edited.Revision);

        var restored = RuleSnapshot.Restore(expectedV2, v2Revision);
        var taggedRef = Assert.Single(restored.ReferenceSelection(restored.Definitions.ForInvestigate("r", [])));
        var legacyRef = Assert.Single(restored.ReferenceSelection(restored.Definitions.ForImplement("r")));
        Assert.Equal(restored.Inventory.AsEnumerable(), mixed.Inventory.AsEnumerable());
        Assert.Equal(new[] { taggedRef, legacyRef }.AsEnumerable(), restored.Inventory.AsEnumerable());
        Assert.Equal(legacyRef.Id, taggedRef.Id);
        Assert.Equal(original.Revision, legacyRef.Revision);
        Assert.Equal(RuleSnapshot.Capture(new RuleSet([tagged], [])).Revision, taggedRef.Revision);
        Assert.NotEqual(legacyRef.Revision, taggedRef.Revision);
        Assert.Equal(legacyRef.Revision, Assert.Single(edited.ReferenceSelection(edited.Definitions.ForImplement("r"))).Revision);
        Assert.NotEqual(taggedRef.Revision, Assert.Single(edited.ReferenceSelection(edited.Definitions.ForInvestigate("r", []))).Revision);
    }

    [Fact]
    public void Selection_references_keep_identical_occurrences_and_the_supplied_order()
    {
        var rule = Sample;
        var other = rule with { Text = "Different guidance." };
        var excluded = rule with { Repos = ["A-foreign"] };
        var captured = RuleSnapshot.Capture(new RuleSet([rule, excluded, other, rule], []));
        var restored = RuleSnapshot.Restore(captured.Payload, captured.Revision);
        Assert.Equal(captured.Inventory.AsEnumerable(), restored.Inventory.AsEnumerable());

        var review = restored.Definitions.ForReview("alpha", ["src/a"]);
        Assert.Equal(3, review.Count);
        Assert.Equal(4, restored.Inventory.Count);
        var selection = new[] { review[2], review[0], review[1], review[0] };
        var references = restored.ReferenceSelection(selection);
        Assert.Equal(new[] { 3, 1, 2, 1 }, references.Select(reference => reference.Position));
        for (var i = 0; i < references.Count; i++)
        {
            Assert.Same(selection[i], restored.Definitions.Rules[references[i].Position]);
            Assert.Equal(restored.Inventory[references[i].Position], references[i]);
        }
        Assert.Equal(references[0].Revision, references[2].Revision);
        Assert.NotEqual(references[0].Revision, references[1].Revision);
        Assert.All(restored.Inventory, reference => Assert.Equal(rule.Id, reference.Id));
        Assert.Throws<ArgumentException>(() => restored.ReferenceSelection([review[0] with { }]));
    }

    [Fact]
    public void An_empty_rule_set_is_an_explicit_versioned_capture()
    {
        var snapshot = RuleSnapshot.Capture(RuleSet.Empty);

        Assert.Equal("""{"version":1,"rules":[]}""", snapshot.Payload);
        var restored = RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision);
        Assert.Empty(restored.Definitions.Rules);
        Assert.Empty(restored.Inventory);
        Assert.Empty(restored.ReferenceSelection([]));
    }

    [Fact]
    public void A_partial_load_cannot_be_captured()
    {
        var partial = new RuleSet([Sample], [new RuleProblem("bad.md", "no front matter")]);

        Assert.Throws<ArgumentException>(() => RuleSnapshot.Capture(partial));
    }

    [Theory]
    [InlineData("""{"version":1,"rules":[]}""", false)] // Different content under the original revision.
    [InlineData("""{"version":99,"rules":[]}""", true)]
    [InlineData("""{ "version":1,"rules":[]}""", true)] // Noncanonical JSON with a matching digest.
    [InlineData("""{"version":1}""", true)] // Missing definitions are not an empty capture.
    public void Restore_rejects_unusable_snapshot_data(string payload, bool matchingRevision)
    {
        var revision = matchingRevision
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            : RuleSnapshot.Capture(new RuleSet([Sample], [])).Revision;

        Assert.Throws<InvalidDataException>(() => RuleSnapshot.Restore(payload, revision));
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
