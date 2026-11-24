namespace CFactory.Core.Tests;

public class RuleGlobTests
{
    [Theory]
    [InlineData("*.proto", "a.proto", true)]
    [InlineData("*.proto", "src/a.proto", false)]
    [InlineData("**/*.proto", "a.proto", true)]
    [InlineData("**/*.proto", "src/api/a.proto", true)]
    [InlineData("src/Api/**", "src/Api/Orders.cs", true)]
    [InlineData("src/Api/**", "src/Api/v2/Orders.cs", true)]
    [InlineData("src/Api/**", "src/Apix/Orders.cs", false)]
    [InlineData("src/api/*.cs", "SRC/Api/Orders.CS", true)]
    [InlineData("src/?.cs", "src/a.cs", true)]
    [InlineData("src/?.cs", "src/ab.cs", false)]
    [InlineData("docs/**/*.md", "docs/a.md", true)]
    [InlineData("src/**", "src\\Räksmörgås mapp\\a b.cs", true)]
    [InlineData("a.b", "aXb", false)]
    public void Globs_match_whole_paths_from_the_repository_root(string glob, string path, bool expected)
    {
        Assert.Equal(expected, RuleGlob.IsMatch(glob, path));
    }

    [Fact]
    public void A_glob_without_a_slash_or_double_star_looks_unanchored()
    {
        Assert.True(RuleGlob.LooksUnanchored("*.proto"));
        Assert.False(RuleGlob.LooksUnanchored("**/*.proto"));
        Assert.False(RuleGlob.LooksUnanchored("src/*.cs"));
    }
}
