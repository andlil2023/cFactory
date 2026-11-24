namespace CFactory.Core.Tests;

public sealed class RuleSetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Rule(string kind, string tags = "") => $"---\nkind: {kind}\n{tags}---\nText.";

    private RuleSet LoadSample()
    {
        Write("general.md", Rule("coding"));
        Write("server.md", Rule("coding", "repos: c4D_Server\n"));
        Write("client.md", Rule("coding", "repos: c4D\n"));
        Write("paths.md", Rule("coding", "repos: c4D_Server\npaths: src/Api/**\n"));
        Write("look.md", Rule("review"));
        return RuleSet.Load(new RulesLocation(_dir, false));
    }

    [Fact]
    public void Rules_load_with_ids_from_their_paths()
    {
        Write("general.md", Rule("coding"));
        Write("server/grpc-contract.md", Rule("review"));

        var set = RuleSet.Load(new RulesLocation(_dir, false));

        Assert.Equal(["general", "server/grpc-contract"], set.Rules.Select(r => r.Id).Order().ToList());
        Assert.Empty(set.Problems);
    }

    [Fact]
    public void Readme_files_and_dot_folders_are_not_rules()
    {
        Write("README.md", "no front matter");
        Write("sub/readme.md", "no front matter");
        Write(".git/hooks/notes.md", "no front matter");
        Write(".git/README.md", "no front matter");

        var set = RuleSet.Load(new RulesLocation(_dir, false));

        Assert.Empty(set.Rules);
        Assert.Empty(set.Problems);
    }

    [Fact]
    public void A_malformed_file_is_a_problem_and_the_others_still_load()
    {
        Write("good.md", Rule("coding"));
        var bad = Write("bad.md", "Just text.");

        var set = RuleSet.Load(new RulesLocation(_dir, false));

        Assert.Equal(["good"], set.Rules.Select(r => r.Id));
        Assert.Equal([new RuleProblem(bad, "no front matter")], set.Problems);
    }

    [Fact]
    public void A_missing_default_folder_is_no_rules()
    {
        var set = RuleSet.Load(new RulesLocation(Path.Combine(_dir, "nope"), false));

        Assert.Same(RuleSet.Empty, set);
    }

    [Fact]
    public void A_missing_explicit_folder_is_a_problem()
    {
        var path = Path.Combine(_dir, "nope");

        var set = RuleSet.Load(new RulesLocation(path, true));

        Assert.Empty(set.Rules);
        Assert.Equal([new RuleProblem(path, "rules folder not found")], set.Problems);
    }

    [Fact]
    public void Implement_gets_the_coding_rules_of_its_repository()
    {
        var ids = LoadSample().ForImplement("c4d_server").Select(r => r.Id);

        Assert.Equal(["general", "paths", "server"], ids);
    }

    [Fact]
    public void Review_gets_coding_and_review_rules_matching_the_changed_files()
    {
        var set = LoadSample();

        Assert.Equal(["general", "look", "server"], set.ForReview("c4D_Server", ["src/Web/a.cs"]).Select(r => r.Id));
        Assert.Equal(["general", "look", "paths", "server"], set.ForReview("c4D_Server", ["src/Api/a.cs"]).Select(r => r.Id));
    }
}
