using System.Diagnostics;

namespace CFactory.Core.Tests;

/// <summary>Creates a directory junction (a symbolic link when allowed, else <c>mklink /J</c>).</summary>
internal static class Junctions
{
    public static bool TryCreate(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Symbolic links need a privilege; a junction does not.
        }
        try
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            mklink.StandardOutput.ReadToEnd();
            mklink.StandardError.ReadToEnd();
            mklink.WaitForExit();
            return mklink.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Null when a directory link can be created here, else why not.</summary>
    public static string? Unavailable()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-junction-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "target"));
            return TryCreate(Path.Combine(root, "link"), Path.Combine(root, "target"))
                ? null
                : "Neither a symbolic link nor a junction can be created in this environment.";
        }
        finally
        {
            // Delete the reparse point itself before recursively deleting its parent. Some Windows environments
            // deny recursive deletion of a directory containing a junction even though deleting the link is allowed.
            var link = Path.Combine(root, "link");
            try { if (Directory.Exists(link)) Directory.Delete(link); } catch (IOException) { }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

/// <summary>A fact that is reported as skipped, with a reason, when no directory link can be created.</summary>
public sealed class JunctionFactAttribute : FactAttribute
{
    public JunctionFactAttribute()
    {
        if (Junctions.Unavailable() is { } reason) Skip = reason;
    }
}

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
    public void Planning_example_can_be_added_and_refreshed_without_disturbing_operator_rules()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CFactory.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var example = Path.Combine(root.FullName, "rules", "planning", "redundant-test-deletion.md");
        var operatorPath = Write("operator.md", Rule("coding") + " Operator guidance.");
        var originalBytes = File.ReadAllBytes(operatorPath);
        var location = new RulesLocation(_dir, true);

        void AssertOperator(RuleSet set)
        {
            Assert.Empty(set.Problems);
            Assert.Equal(originalBytes, File.ReadAllBytes(operatorPath));
            var rule = Assert.Single(set.Rules, r => r.Id == "operator");
            Assert.Equal("Text. Operator guidance.", rule.Text.Trim());
        }

        AssertOperator(RuleSet.Load(location));
        var destination = Path.Combine(_dir, "planning", "redundant-test-deletion.md");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(example, destination);
        void AssertExampleAndOperator()
        {
            var set = RuleSet.Load(location);
            AssertOperator(set);
            Assert.Contains(set.ForInvestigate("repo", []), r => r.Id == "planning/redundant-test-deletion");
            Assert.Contains(set.ForReplan("repo", []), r => r.Id == "planning/redundant-test-deletion");
            Assert.DoesNotContain(set.ForImplement("repo"), r => r.Id == "planning/redundant-test-deletion");
            Assert.DoesNotContain(set.ForReview("repo", ["file.cs"]), r => r.Id == "planning/redundant-test-deletion");
        }
        AssertExampleAndOperator();
        File.WriteAllText(destination, "outdated copy");
        File.Copy(example, destination, overwrite: true);
        AssertExampleAndOperator();
        Assert.Equal(File.ReadAllBytes(example), File.ReadAllBytes(destination));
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
    public void A_file_that_cannot_be_read_is_a_problem_and_the_others_still_load()
    {
        Write("good.md", Rule("coding"));
        var locked = Write("locked.md", Rule("coding"));
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var set = RuleSet.Load(new RulesLocation(_dir, false));

        Assert.Equal(["good"], set.Rules.Select(r => r.Id));
        var problem = Assert.Single(set.Problems);
        Assert.Equal(locked, problem.File);
        Assert.StartsWith("cannot be read: ", problem.Reason);
    }

    [JunctionFact]
    public void A_linked_folder_is_not_followed()
    {
        var outside = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "elsewhere.md"), Rule("coding"));
            Write("general.md", Rule("coding"));
            Assert.True(Junctions.TryCreate(Path.Combine(_dir, "linked"), outside), "could not create the junction");

            var set = RuleSet.Load(new RulesLocation(_dir, false));

            Assert.Equal(["general"], set.Rules.Select(r => r.Id));
            Assert.Empty(set.Problems);
        }
        finally
        {
            var link = Path.Combine(_dir, "linked");
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(outside)) Directory.Delete(outside, true);
        }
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
