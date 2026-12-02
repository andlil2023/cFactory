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
    /// </summary>
    public async Task<GitResult> RunAsync(
        string? workingDirectory, IReadOnlyList<string> options, IReadOnlyList<string> command, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, bool strictRawOutput = false)
    {
        ct.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = BuildStartInfo(workingDirectory, options, command, environment) };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new WorkspaceException($"could not start git ({gitPath}): {ex.Message}");
        }

        try
        {
            // Nothing is ever sent on stdin: closing it makes any attempt to prompt fail at once.
            process.StandardInput.Close();
            // Both pipes are drained concurrently so that neither can fill up and block the child.
            var stdoutTask = strictRawOutput ? ReadRawUtf8Async(process.StandardOutput.BaseStream, ct) : process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return new GitResult(process.ExitCode, await stdoutTask, await stderrTask);
        }
        finally
        {
            // Covers cancellation and every exception: no git process may outlive the call.
            KillTree(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    /// <summary>Like <see cref="RunAsync"/>, but a non-zero exit becomes a <see cref="WorkspaceException"/>.</summary>
    public async Task<string> RunCheckedAsync(
        string? workingDirectory, IReadOnlyList<string> options, IReadOnlyList<string> command, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var result = await RunAsync(workingDirectory, options, command, ct, environment);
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

    private static async Task<string> ReadRawUtf8Async(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        try { return new UTF8Encoding(false, true).GetString(buffer.ToArray()); }
        catch (DecoderFallbackException) { throw new WorkspaceException("checkpoint unavailable: Git returned a filename that is not valid UTF-8."); }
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
