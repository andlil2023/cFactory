using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

public sealed class BenchCaseFormatException(string reason) : Exception(reason);

/// <summary>One benchmark case: a PBI, the repository and commit it starts from, and its grader.</summary>
/// <param name="Commands">The grader commands from grade/commands.json; null means the repository's verify commands.</param>
public sealed record BenchCase(
    string Name, string Repo, string BaseCommit, string Title, string PbiText, string Folder,
    IReadOnlyList<VerifyCommand>? Commands)
{
    public string GradeFilesFolder => Path.Combine(Folder, "grade", "files");
}

public sealed record BenchCaseProblem(string Case, string Reason);

public sealed record BenchCaseLoad(IReadOnlyList<BenchCase> Cases, IReadOnlyList<BenchCaseProblem> Problems);

public static partial class BenchCases
{
    [GeneratedRegex(@"^[a-z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Reads case.md: front matter (repo, baseCommit, title, all required), then the PBI text.</summary>
    public static (string Repo, string BaseCommit, string Title, string Text) ParseCaseFile(string content)
    {
        var lines = content.TrimStart('﻿').Replace("\r\n", "\n").Split('\n');
        if (lines[0] != "---") throw new BenchCaseFormatException("no front matter");
        var end = Array.IndexOf(lines, "---", 1);
        if (end < 0) throw new BenchCaseFormatException("front matter is not closed");

        var values = new Dictionary<string, string>();
        foreach (var line in lines[1..end])
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) throw new BenchCaseFormatException($"line '{line}' is not 'key: value'");
            var key = line[..colon].Trim();
            if (key is not ("repo" or "baseCommit" or "title"))
                throw new BenchCaseFormatException($"unknown key '{key}'");
            var value = line[(colon + 1)..].Trim();
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1].Trim();
            if (!values.TryAdd(key, value)) throw new BenchCaseFormatException($"duplicate key '{key}'");
        }
        foreach (var required in new[] { "repo", "baseCommit", "title" })
            if (!values.TryGetValue(required, out var v) || v.Length == 0)
                throw new BenchCaseFormatException($"{required} is required");

        var text = string.Join("\n", lines[(end + 1)..]).Trim();
        if (text.Length == 0) throw new BenchCaseFormatException("the PBI text is empty");
        return (values["repo"], values["baseCommit"], values["title"], text);
    }

    /// <summary>Reads commands.json; throws <see cref="BenchCaseFormatException"/> when it is unreadable or invalid.</summary>
    public static List<VerifyCommand> ParseCommands(string json)
    {
        List<VerifyCommand>? commands;
        try
        {
            commands = JsonSerializer.Deserialize<List<VerifyCommand>>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new BenchCaseFormatException($"commands.json cannot be read: {ex.Message}");
        }
        if (commands is null || commands.Count == 0) throw new BenchCaseFormatException("commands.json holds no commands");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < commands.Count; i++)
        {
            var c = commands[i];
            var at = $"commands.json[{i}]";
            if (c is null) throw new BenchCaseFormatException($"{at} must not be null");
            if (string.IsNullOrEmpty(c.Name)) throw new BenchCaseFormatException($"{at}.name must not be empty");
            if (!names.Add(c.Name)) throw new BenchCaseFormatException($"{at}.name '{c.Name}' is used more than once");
            if (string.IsNullOrWhiteSpace(c.Command)) throw new BenchCaseFormatException($"{at}.command must not be empty");
            if (c.Args is null || c.Args.Any(a => a is null)) throw new BenchCaseFormatException($"{at}.args must not hold null");
            if (c.TimeoutMinutes < 1) throw new BenchCaseFormatException($"{at}.timeoutMinutes must be at least 1");
            if (c.Env is null || c.Env.Any(e => string.IsNullOrEmpty(e.Key) || e.Key.Contains('=') || e.Value is null))
                throw new BenchCaseFormatException($"{at}.env is invalid");
        }
        return commands;
    }

    /// <summary>Loads and validates every case folder. A missing cases folder holds no cases.</summary>
    public static async Task<BenchCaseLoad> LoadAsync(
        string folder, FactoryConfig config, IWorkspaceProvider workspaces, CancellationToken ct)
    {
        var cases = new List<BenchCase>();
        var problems = new List<BenchCaseProblem>();
        if (!Directory.Exists(folder)) return new BenchCaseLoad(cases, problems);

        foreach (var dir in Directory.GetDirectories(folder).OrderBy(d => d, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            void Problem(string reason) => problems.Add(new BenchCaseProblem(name, reason));

            if (!NamePattern().IsMatch(name))
            {
                Problem("the case name must match [a-z0-9-]+");
                continue;
            }

            var caseFile = Path.Combine(dir, "case.md");
            if (!File.Exists(caseFile))
            {
                Problem("case.md is missing");
                continue;
            }

            (string Repo, string BaseCommit, string Title, string Text) parsed;
            try
            {
                parsed = ParseCaseFile(await File.ReadAllTextAsync(caseFile, ct));
            }
            catch (BenchCaseFormatException ex)
            {
                Problem(ex.Message);
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Problem($"case.md cannot be read: {ex.Message}");
                continue;
            }

            var ok = true;
            string repoName = parsed.Repo;
            if (!config.TryGetRepo(parsed.Repo, out repoName, out var repo))
            {
                Problem($"repository '{parsed.Repo}' is not configured");
                ok = false;
            }
            else
            {
                bool exists;
                try
                {
                    exists = await workspaces.CommitExistsAsync(repo.Path, parsed.BaseCommit, ct);
                }
                catch (WorkspaceException ex)
                {
                    Problem($"baseCommit '{parsed.BaseCommit}' could not be checked: {ex.Message}");
                    exists = true;
                    ok = false;
                }
                if (!exists)
                {
                    Problem($"baseCommit '{parsed.BaseCommit}' does not exist in repository '{repoName}'");
                    ok = false;
                }
            }

            List<VerifyCommand>? commands = null;
            var commandsFile = Path.Combine(dir, "grade", "commands.json");
            if (File.Exists(commandsFile))
            {
                try
                {
                    commands = ParseCommands(await File.ReadAllTextAsync(commandsFile, ct));
                }
                catch (BenchCaseFormatException ex)
                {
                    Problem(ex.Message);
                    ok = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Problem($"commands.json cannot be read: {ex.Message}");
                    ok = false;
                }
            }

            if (ok) cases.Add(new BenchCase(name, repoName, parsed.BaseCommit, parsed.Title, parsed.Text, dir, commands));
        }
        return new BenchCaseLoad(cases, problems);
    }
}
