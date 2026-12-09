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

        var restored = RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision).Definitions;
        Assert.Empty(restored.Problems);
        var actual = Assert.Single(restored.Rules);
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
    public void Every_definition_field_contributes_to_the_revision(string field)
    {
        var rule = Sample;
        var changed = field switch
        {
            "id" => rule with { Id = "another" },
            "text" => rule with { Text = rule.Text + " More." },
            "repos" => rule with { Repos = ["other"] },
            "paths" => rule with { Paths = ["docs/**"] },
            "kind" => rule with { Kind = RuleKind.Coding },
            "severity" => rule with { Severity = RuleSeverity.Must },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var original = RuleSnapshot.Capture(new RuleSet([rule], []));
        var modified = RuleSnapshot.Capture(new RuleSet([changed], []));

        Assert.NotEqual(original.Revision, modified.Revision);
    }

    [Fact]
    public void An_empty_rule_set_is_an_explicit_versioned_capture()
    {
        var snapshot = RuleSnapshot.Capture(RuleSet.Empty);

        Assert.Equal("""{"version":1,"rules":[]}""", snapshot.Payload);
        Assert.Empty(RuleSnapshot.Restore(snapshot.Payload, snapshot.Revision).Definitions.Rules);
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
