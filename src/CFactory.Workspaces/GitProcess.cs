using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CFactory.Core;

namespace CFactory.Workspaces;

internal sealed record GitResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Runs one git command as a child process and captures its output.</summary>
internal sealed class GitProcess(string gitPath)
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private long started;

    /// <summary>How many git processes this instance has started; lets tests measure git process cost.</summary>
    public long Started => Interlocked.Read(ref started);

    /// <summary>
    /// Variables that tell git where the repository, work tree or index is. Inherited from the factory's own
    /// environment they would override the explicit locations every command passes.
    /// </summary>
    private static readonly string[] LocationVariables =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_INDEX_FILE",
        "GIT_COMMON_DIR",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_NAMESPACE",
    ];

    /// <summary>
    /// Runs <c>git &lt;options&gt; &lt;command&gt;</c>. <paramref name="options"/> are git's own options (such as
    /// <c>-C</c> or <c>--git-dir</c>); <paramref name="command"/> starts with the subcommand.
    /// <paramref name="environment"/> sets variables for this one command only (after the location variables were
    /// cleared), for example <c>GIT_INDEX_FILE</c>.
    /// On cancellation the whole process tree is killed and <see cref="OperationCanceledException"/> is thrown.
    /// <paramref name="input"/> is optional UTF-8 stdin data for commands that take path lists.
    /// <paramref name="strictUtf8Stdout"/> decodes stdout without BOM detection or invalid-byte replacement.
    /// </summary>
    public async Task<GitResult> RunAsync(
        string? workingDirectory, IReadOnlyList<string> options, IReadOnlyList<string> command, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, string? input = null, bool strictUtf8Stdout = false)
    {
        ct.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = BuildStartInfo(workingDirectory, options, command, environment) };
        try
        {
            process.Start();
            Interlocked.Increment(ref started);
        }
        catch (Win32Exception ex)
        {
            throw new WorkspaceException($"could not start git ({gitPath}): {ex.Message}");
        }

        try
        {
            // Drain both output pipes even while writing input so a full pipe cannot block the child.
            var stdoutTask = strictUtf8Stdout
                ? ReadStrictUtf8Async(process.StandardOutput.BaseStream, ct)
                : process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            if (input is not null)
                await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            // No interactive input: closing stdin makes any attempt to prompt fail at once.
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            return new GitResult(process.ExitCode, await stdoutTask, await stderrTask);
        }
        finally
        {
            // Kill is asynchronous. Wait for git to release index handles before callers remove temporary files.
            KillTree(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task<string> ReadStrictUtf8Async(Stream source, CancellationToken ct)
    {
        // The first bytes may be part of a Git pathname, not a byte-order mark.
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct);
        try { return StrictUtf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
        catch (DecoderFallbackException) { throw new WorkspaceException("Git returned a filename that is not valid UTF-8."); }
    }

    /// <summary>Like <see cref="RunAsync"/>, but a non-zero exit becomes a <see cref="WorkspaceException"/>.</summary>
    public async Task<string> RunCheckedAsync(
        string? workingDirectory, IReadOnlyList<string> options, IReadOnlyList<string> command, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, string? input = null, bool strictUtf8Stdout = false)
    {
        var result = await RunAsync(workingDirectory, options, command, ct, environment, input, strictUtf8Stdout);
        if (result.ExitCode != 0) throw Failure(command, result);
        return result.Stdout;
    }

    /// <summary><c>git &lt;first argument&gt; failed: &lt;first non-empty stderr line&gt;</c>.</summary>
    public static WorkspaceException Failure(IReadOnlyList<string> command, GitResult result)
    {
        var firstLine = result.Stderr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? $"exit code {result.ExitCode}";
        return new WorkspaceException($"git {command[0]} failed: {firstLine}");
    }

    private ProcessStartInfo BuildStartInfo(string? workingDirectory, IReadOnlyList<string> options, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string>? environment)
    {
        var psi = new ProcessStartInfo(gitPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
        foreach (var arg in options) psi.ArgumentList.Add(arg);
        foreach (var arg in command) psi.ArgumentList.Add(arg);

        foreach (var name in LocationVariables) psi.Environment.Remove(name);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Programs git starts by bare name (sh, helpers) are never looked up in the current directory.
        psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        if (environment is not null)
            foreach (var (name, value) in environment) psi.Environment[name] = value;
        return psi;
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Exited or access denied while exiting; nothing more to do.
        }
    }
}
