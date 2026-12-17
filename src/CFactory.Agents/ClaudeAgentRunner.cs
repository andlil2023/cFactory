using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CFactory.Core;

namespace CFactory.Agents;

/// <summary>Runs one headless `claude -p` process per request. The prompt goes in on stdin.</summary>
public sealed class ClaudeAgentRunner(string claudePath) : IAgentRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    /// Agents use the developer's subscription login, never an API key: credentials the factory's own
    /// environment may carry must not reach the child, whichever way the CLI would prefer them.
    /// </summary>
    private static readonly string[] ApiCredentialVariables = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"];

    /// <summary>
    /// Variables a parent Claude Code session sets for its children. The factory may itself be started from
    /// a Claude Code terminal; the agent must not look like a child of that session or reuse its messaging socket.
    /// </summary>
    private static readonly string[] InheritedSessionVariables =
    [
        "CLAUDECODE",
        "CLAUDE_CODE_ENTRYPOINT",
        "CLAUDE_CODE_EXECPATH",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_CODE_SESSION_ATTENDED",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_CHILD_NOTES_DIR",
        "CLAUDE_CODE_MESSAGING_SOCKET",
        "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_PID",
        "CLAUDE_EFFORT",
    ];

    /// <summary>The full argument list: the fixed stream flags, the model, then the request's tool profile flags.</summary>
    public static IReadOnlyList<string> BuildArguments(AgentRequest request) =>
        ["-p", "--output-format", "stream-json", "--verbose", "--model", request.Model,
            .. request.Tools == ToolProfile.WorktreeEditVerify
                ? ClaudeArgs.WorktreeEditVerify(request.AllowedCommands)
                : ClaudeArgs.For(request.Tools)];

    public async Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = BuildStartInfo(request) };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return Failure($"claude executable not found: {claudePath}");
        }
        catch (Win32Exception ex)
        {
            return Failure($"could not start claude ({claudePath}): {ex.Message}");
        }

        Task<PumpResult?>? pumpTask = null;
        try
        {
            using var killOnCancel = ct.Register(() => KillTree(process));

            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            // Read stdout while the prompt is written: a child that emits output before it has read all of its
            // stdin would otherwise fill the pipe and deadlock with this write.
            pumpTask = PumpStdoutAsync(process, onOutput, ct);
            await WritePromptAsync(process, request.Prompt, ct);
            var result = await pumpTask;

            await process.WaitForExitAsync(ct);
            var stderr = (await stderrTask).Trim();
            // Cancellation can kill the child and complete every pipe/exit task
            // normally before those tasks observe the token. Never turn that race
            // into a regular process failure (or a successful result).
            ct.ThrowIfCancellationRequested();

            if (result is not null)
                return ToAgentResult(result.Result, result.LastLimit);

            var detail = stderr.Length > 0 ? $": {stderr}" : "";
            return process.ExitCode == 0
                ? Failure("claude finished without a result" + detail)
                : Failure($"claude exited with code {process.ExitCode}{detail}");
        }
        finally
        {
            // Covers cancellation, exceptions from onOutput and early returns: nothing may outlive the call.
            KillTree(process);
            // The pump must be done before the process is disposed and before this call ends: no onOutput after return.
            if (pumpTask is not null)
            {
                try { await pumpTask; }
                catch (Exception) { /* its failure was already surfaced, or the run was cancelled */ }
            }
        }
    }

    internal ProcessStartInfo BuildStartInfo(AgentRequest request)
    {
        var (fileName, prefix) = ExecutableResolver.Resolve(claudePath);
        var args = BuildArguments(request);

        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (prefix.Length == 0)
        {
            foreach (var arg in args) psi.ArgumentList.Add(arg);
        }
        else
        {
            // cmd.exe /c needs the whole command wrapped in one more pair of quotes: /s /c ""path" args"
            var quotedPath = prefix["/c ".Length..];
            psi.Arguments = $"/s /c \"{quotedPath} {string.Join(' ', args.Select(ExecutableResolver.QuoteForCmd))}\"";
        }

        foreach (var name in InheritedSessionVariables.Concat(ApiCredentialVariables)) psi.Environment.Remove(name);
        // The working directory is the agent's worktree: a claude.cmd shim run by cmd.exe there must not pick up an
        // agent-written node.cmd or node.exe from it.
        psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        if (request.Tools == ToolProfile.WorktreeEditVerify && request.CommandTimeoutMinutes is { } minutes)
        {
            var ms = ((long)minutes * 60000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["BASH_DEFAULT_TIMEOUT_MS"] = ms;
            psi.Environment["BASH_MAX_TIMEOUT_MS"] = ms;
        }
        else
        {
            psi.Environment.Remove("BASH_DEFAULT_TIMEOUT_MS");
            psi.Environment.Remove("BASH_MAX_TIMEOUT_MS");
        }
        return psi;
    }

    internal sealed record PumpResult(ClaudeResult Result, ClaudeRateLimit? LastLimit);

    /// <summary>Builds the AgentResult for a result line, applying the usage-limit rule.</summary>
    internal static AgentResult ToAgentResult(ClaudeResult result, ClaudeRateLimit? lastLimit)
    {
        var (limited, resetsAt) = ClaudeStreamParser.EvaluateLimit(result, lastLimit);
        return new AgentResult(!result.IsError, result.ErrorText, result.InputTokens, result.OutputTokens, result.ResultText, limited, resetsAt,
            new ExecutionUsage(result.CacheCreationTokens, result.CacheReadTokens, result.CostUsd, result.Turns, result.ApiDurationMs));
    }

    private static async Task<PumpResult?> PumpStdoutAsync(Process process, Func<AgentOutput, Task> onOutput, CancellationToken ct)
    {
        try
        {
            ClaudeResult? result = null;
            ClaudeRateLimit? lastLimit = null;
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                foreach (var ev in ClaudeStreamParser.ParseLine(line))
                {
                    if (ev is ClaudeOutput output) await onOutput(output.Output);
                    else if (ev is ClaudeResult r) result = r;
                    else if (ev is ClaudeRateLimit rl) lastLimit = rl;
                }
            }
            return result is null ? null : new PumpResult(result, lastLimit);
        }
        catch
        {
            // Stop the child so a prompt write that is blocked on it ends (an IOException, tolerated there).
            KillTree(process);
            throw;
        }
    }

    private static async Task WritePromptAsync(Process process, string prompt, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited before reading its input; its exit code and stderr explain why.
        }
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

    private static AgentResult Failure(string error) => new(false, error, 0, 0);
}
