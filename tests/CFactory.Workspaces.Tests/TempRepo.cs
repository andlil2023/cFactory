using System.Diagnostics;
using System.Text;

namespace CFactory.Workspaces.Tests;

/// <summary>
/// A throw-away git repository on branch <c>main</c> with one commit, in a temp folder whose name contains a space.
/// Everything git needs (identity, no signing, no line-ending conversion) is set locally, so the developer's global
/// git config does not matter. Worktrees made by the tests go under <see cref="WorktreeRoot"/>, outside the repository.
/// </summary>
internal sealed class TempRepo : IDisposable
{
    public const string UserName = "CFactory Test";
    public const string UserEmail = "cfactory-test@example.invalid";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public string Root { get; }
    public string Path { get; }
    public string WorktreeRoot { get; }

    /// <param name="files">Files of the initial commit; each file's content is its own name.</param>
    public TempRepo(params string[] files) : this(null, files) { }

    // Explicit template selection avoids changing process-wide environment in fixture tests.
    internal TempRepo(string? templateDirectory, string[] files)
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cfactory ws " + Guid.NewGuid().ToString("N")[..8]);
        Path = System.IO.Path.Combine(Root, "repo");
        WorktreeRoot = System.IO.Path.Combine(Root, "worktrees");
        Directory.CreateDirectory(Path);
        Directory.CreateDirectory(WorktreeRoot);

        if (templateDirectory is null)
            Git("init", "--quiet", "-b", "main");
        else
            Git("init", "--quiet", "-b", "main", "--template=" + templateDirectory);

        // Ask Git to parse the config, including any template-supplied syntax. If a key
        // already exists, retain git config's original replacement/error semantics.
        var existing = TryRun(Path, "config", "--local", "--get-regexp",
            "^(user\\.(name|email)|commit\\.gpgsign|core\\.autocrlf)$");
        // An environment-selected Git directory or common directory may use a
        // different config. Let Git write it rather than guessing its location.
        var configPath = System.IO.Path.Combine(Path, ".git", "config");
        var standardLayout = Environment.GetEnvironmentVariable("GIT_DIR") is null
            && Environment.GetEnvironmentVariable("GIT_COMMON_DIR") is null
            && Environment.GetEnvironmentVariable("GIT_CONFIG") is null
            && File.Exists(configPath);
        if (existing.ExitCode == 1 && standardLayout)
        {
            File.AppendAllText(configPath,
                $"\n[user]\n\tname = {UserName}\n\temail = {UserEmail}\n" +
                "[commit]\n\tgpgsign = false\n[core]\n\tautocrlf = false\n", Utf8NoBom);
        }
        else if (existing.ExitCode == 0 || existing.ExitCode == 1)
        {
            Git("config", "user.name", UserName);
            Git("config", "user.email", UserEmail);
            Git("config", "commit.gpgsign", "false");
            Git("config", "core.autocrlf", "false");
        }
        else
        {
            throw new InvalidOperationException($"git config failed ({existing.ExitCode}): {existing.Stderr}");
        }

        foreach (var file in files.Length == 0 ? ["a.txt", "b.txt"] : files)
            WriteFile(file, file + "\n");
        Git("add", "-A");
        Git("commit", "--quiet", "-m", "initial");
    }

    public string WorktreePath(string name) => System.IO.Path.Combine(WorktreeRoot, name);

    public void WriteFile(string relativePath, string content)
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
    }

    /// <summary>Runs git in this repository and returns its trimmed stdout; throws on a non-zero exit.</summary>
    public string Git(params string[] args) => Run(Path, args);

    public static string Run(string directory, params string[] args)
    {
        var result = TryRun(directory, args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.Stderr}");
        return result.Stdout.Trim();
    }

    public static (int ExitCode, string Stdout, string Stderr) TryRun(string directory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(directory);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr.Result);
    }

    public void Dispose() => DeleteFolder(Root);

    /// <summary>
    /// Deletes a folder that may hold read-only files (git makes object files read-only). Directory links (junctions)
    /// are deleted as links, never followed.
    /// </summary>
    public static void DeleteFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                DeleteTree(new DirectoryInfo(path));
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                // A git process that was just killed may still hold a handle for a moment.
                Thread.Sleep(200);
            }
        }
    }

    private static void DeleteTree(DirectoryInfo directory)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            directory.Delete(); // removes the link only
            return;
        }
        foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            if (entry is DirectoryInfo subdirectory)
            {
                DeleteTree(subdirectory);
            }
            else
            {
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }
        }
        directory.Attributes = FileAttributes.Directory;
        directory.Delete();
    }

    /// <summary>Creates a directory junction (needs no admin rights, unlike a symbolic link).</summary>
    public static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(link)!);
        var psi = new ProcessStartInfo("cmd.exe")
        {
            // /s: cmd strips only the outer pair of quotes, so the quoted paths survive.
            Arguments = $"/s /c \"mklink /J \"{link}\" \"{target}\"\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
            throw new InvalidOperationException($"mklink /J failed ({process.ExitCode}): {stderr.Result}");
    }
}
