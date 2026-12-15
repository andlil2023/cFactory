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
    public void Output_rejects_unsafe_names_before_broad_glob_matching(string? path)
    {
        Assert.Equal(ArtifactPathDecision.InvalidInput,
            ArtifactPathPolicy.EvaluateOutput(Output("**", ".txt"), path));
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
