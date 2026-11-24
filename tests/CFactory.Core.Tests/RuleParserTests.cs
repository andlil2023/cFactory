namespace CFactory.Core.Tests;

public class RuleParserTests
{
    [Fact]
    public void A_full_rule_parses()
    {
        var rule = RuleParser.Parse("server/api",
            "---\nkind: coding\nseverity: should\nrepos: [c4D_Server, c4D]\npaths: [\"src/Api/**\", '**/*.proto']\n---\nNever renumber.\n");

        Assert.Equal("server/api", rule.Id);
        Assert.Equal(RuleKind.Coding, rule.Kind);
        Assert.Equal(RuleSeverity.Should, rule.Severity);
        Assert.Equal(["c4D_Server", "c4D"], rule.Repos);
        Assert.Equal(["src/Api/**", "**/*.proto"], rule.Paths);
        Assert.Equal("Never renumber.", rule.Text);
    }

    [Fact]
    public void Only_kind_is_required()
    {
        var rule = RuleParser.Parse("x", "---\nkind: review\n---\nLook for X.");

        Assert.Equal(RuleKind.Review, rule.Kind);
        Assert.Equal(RuleSeverity.Must, rule.Severity);
        Assert.Empty(rule.Repos);
        Assert.Empty(rule.Paths);
    }

    [Fact]
    public void A_scalar_is_a_one_item_list()
    {
        var rule = RuleParser.Parse("x", "---\nkind: coding\nrepos: c4D\n---\nT");

        Assert.Equal(["c4D"], rule.Repos);
    }

    [Fact]
    public void A_bom_and_crlf_change_nothing()
    {
        var plain = RuleParser.Parse("x", "---\nkind: coding\n---\nText\n");
        var odd = RuleParser.Parse("x", "﻿---\r\nkind: coding\r\n---\r\nText\r\n");

        Assert.Equal(plain.Kind, odd.Kind);
        Assert.Equal(plain.Severity, odd.Severity);
        Assert.Equal(plain.Repos, odd.Repos);
        Assert.Equal(plain.Paths, odd.Paths);
        Assert.Equal(plain.Text, odd.Text);
    }

    [Theory]
    [InlineData("Just text.", "no front matter")]
    [InlineData("---\nkind: coding\nText", "front matter is not closed")]
    [InlineData("---\nkind coding\n---\nT", "line 'kind coding' is not 'key: value'")]
    [InlineData("---\nkind: coding\nchanges: [new]\n---\nT", "unknown key 'changes'")]
    [InlineData("---\nkind: coding\nkind: review\n---\nT", "duplicate key 'kind'")]
    [InlineData("---\nseverity: must\n---\nT", "kind is required")]
    [InlineData("---\nkind: style\n---\nT", "unknown kind 'style'")]
    [InlineData("---\nkind: coding\nseverity: high\n---\nT", "unknown severity 'high'")]
    [InlineData("---\nkind: coding\nrepos: []\n---\nT", "repos must not be an empty list")]
    [InlineData("---\nkind: coding\npaths: [\"src\\Api\\**\"]\n---\nT", "path 'src\\Api\\**' must use forward slashes")]
    [InlineData("---\nkind: coding\n---\n  \n", "the rule text is empty")]
    public void Malformed_content_is_refused_with_its_reason(string content, string reason)
    {
        var e = Assert.Throws<RuleFormatException>(() => RuleParser.Parse("x", content));

        Assert.Equal(reason, e.Message);
    }
}
