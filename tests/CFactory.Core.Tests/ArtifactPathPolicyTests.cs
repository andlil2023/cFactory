namespace CFactory.Core.Tests;

public class ArtifactPathPolicyTests
{
    private static ArtifactGenerationConfig Output(string destination, params string[] suffixes) => new()
    {
        AllowedDestinations = [destination],
        AllowedExtensions = [.. suffixes]
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/root.txt")]
    [InlineData("C:/root.txt")]
    [InlineData("C:relative.txt")]
    [InlineData("dir\\file.txt")]
    [InlineData("dir//file.txt")]
    [InlineData("dir/./file.txt")]
    [InlineData("dir/../file.txt")]
    [InlineData("dir/CON.txt")]
    [InlineData("dir/lpt1.log/file.txt")]
    [InlineData("dir/name./file.txt")]
    [InlineData("dir/name /file.txt")]
    [InlineData("dir/file.txt:stream")]
    [InlineData("dir/\u0001file.txt")]
    [InlineData("dir/.GiT/config.txt")]
    [InlineData("dir/*.txt")]
    [InlineData("dir/?.txt")]
    [InlineData("dir/<file>.txt")]
    public void All_queries_reject_unsafe_names_before_matching_or_alias_lookup(string? path)
    {
        var settings = new ArtifactGenerationConfig
        {
            AllowedDestinations = ["**"], AllowedExtensions = [".txt"], ProtectedPaths = ["**"],
            Projects = new() { ["A"] = new ArtifactProject { BaselineInputs = ["**"] } }
        };
        Assert.Equal(ArtifactPathDecision.InvalidInput, ArtifactPathPolicy.EvaluateOutput(settings, path));
        Assert.Equal(ArtifactPathDecision.InvalidInput, ArtifactPathPolicy.EvaluateProtection(settings, path));
        Assert.Equal(ArtifactPathDecision.InvalidInput, ArtifactPathPolicy.EvaluateBaseline(settings, "A", path));
        Assert.Equal(ArtifactPathDecision.InvalidInput, ArtifactPathPolicy.EvaluateBaseline(settings, "missing", path));
    }

    [Fact]
    public void Baseline_permission_is_project_local_and_independent_of_output()
    {
        var settings = new ArtifactGenerationConfig
        {
            AllowedDestinations = ["tests/**"], AllowedExtensions = [".txt"], ProtectedPaths = ["private/**"],
            Projects = new()
            {
                ["A"] = new ArtifactProject { BaselineInputs = ["tests/**/Generators/*.cs"] },
                ["B"] = new ArtifactProject { BaselineInputs = ["other/**"] },
                ["null"] = new ArtifactProject(),
                ["empty"] = new ArtifactProject { BaselineInputs = [] }
            }
        };
        const string path = "tests/unit/Generators/Example.cs";
        Assert.Equal(ArtifactPathDecision.Match, ArtifactPathPolicy.EvaluateBaseline(settings, "A", path));
        foreach (var alias in new[] { "B", "missing", "null", "empty" })
            Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateBaseline(settings, alias, path));
        Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateBaseline(settings, "A", "tests/unit/Other/Example.cs"));
        Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateBaseline(new ArtifactGenerationConfig(), "A", path));
        Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateOutput(settings, path));
        Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateProtection(settings, path));
    }

    [Theory]
    [InlineData("private/a.txt", ArtifactPathDecision.Match)]
    [InlineData("private/a.cs", ArtifactPathDecision.Match)]
    [InlineData("private-old/a.txt", ArtifactPathDecision.NoMatch)]
    [InlineData("tests/a.txt", ArtifactPathDecision.NoMatch)]
    public void Protection_is_independent_of_output_eligibility(string path, ArtifactPathDecision expected)
    {
        var settings = new ArtifactGenerationConfig
        {
            AllowedDestinations = ["tests/**"],
            AllowedExtensions = [".txt"],
            ProtectedPaths = ["private/**", "tests/secret/**"]
        };
        Assert.Equal(expected, ArtifactPathPolicy.EvaluateProtection(settings, path));
        if (path.StartsWith("private/"))
            Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateOutput(settings, path));
    }

    [Fact]
    public void Protection_matches_disallowed_suffix_inside_destination()
    {
        var settings = new ArtifactGenerationConfig
        {
            AllowedDestinations = ["tests/**"],
            AllowedExtensions = [".txt"],
            ProtectedPaths = ["tests/secret/**"]
        };
        Assert.Equal(ArtifactPathDecision.Match, ArtifactPathPolicy.EvaluateProtection(settings, "tests/secret/a.cs"));
        Assert.Equal(ArtifactPathDecision.NoMatch, ArtifactPathPolicy.EvaluateOutput(settings, "tests/secret/a.cs"));
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".md")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData(".csv")]
    [InlineData(".yaml")]
    [InlineData(".snap")]
    [InlineData(".verified.txt")]
    public void Each_configured_suffix_matches_case_insensitively(string suffix)
    {
        Assert.Equal(ArtifactPathDecision.Match,
            ArtifactPathPolicy.EvaluateOutput(Output("artifacts/**", suffix), "ARTIFACTS/Result" + suffix.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("tests/TestData/Result.txt", ArtifactPathDecision.Match)]
    [InlineData("tests/a/b/TestData/Result.TXT", ArtifactPathDecision.Match)]
    [InlineData("tests/TestDataOld/Result.txt", ArtifactPathDecision.NoMatch)]
    [InlineData("src/tests/TestData/Result.txt", ArtifactPathDecision.NoMatch)]
    [InlineData("tests/TestData/Result.md", ArtifactPathDecision.NoMatch)]
    public void Output_requires_both_root_anchored_destination_and_configured_suffix(string path, ArtifactPathDecision expected)
    {
        Assert.Equal(expected, ArtifactPathPolicy.EvaluateOutput(Output("tests/**/TestData/**", ".txt"), path));
    }

    [Theory]
    [InlineData("Result.VERIFIED.TXT", ArtifactPathDecision.Match)]
    [InlineData("Result.txt", ArtifactPathDecision.NoMatch)]
    [InlineData("Result.verified.txt.exe", ArtifactPathDecision.NoMatch)]
    public void Compound_suffix_is_a_full_configured_suffix(string path, ArtifactPathDecision expected)
    {
        Assert.Equal(expected, ArtifactPathPolicy.EvaluateOutput(Output("**", ".verified.txt"), path));
    }
}
