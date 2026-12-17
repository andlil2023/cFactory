using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace CFactory.Agents.Tests;

internal sealed record PiWorkerCaseResult(string Name, string Status, string? Detail = null);

internal static class PiWorkerGate
{
    internal static readonly IReadOnlyDictionary<string, string> WindowsExclusions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["search probes only starting directory traversal and tolerates a long probe path"] = "Windows-only process behavior",
            ["file search rejects a parent replaced during open before reading"] = "Windows-only process behavior"
        };

    internal static readonly IReadOnlyList<string> RequiredCases =
    [
        "edit provenance keeps the session original, drops reverts and excludes carry-over",
        "factory_check sends internal edits without exposing a model provenance parameter",
        "provenance overflow fails closed",
        "worktree tools read, search and edit regular UTF-8 files",
        "a multi-line edit written with LF endings matches a CRLF file and keeps its CRLF endings",
        "a line-ending-tolerant edit still requires exactly one occurrence",
        "an LF file is edited exactly as before",
        "traversal, absolute paths, metadata, alternate streams, special names and link escapes are refused",
        "search selects files, recursively searches directories and reports valid misses",
        "root searches reject a file replacing the worktree directory",
        "search rejects a named directory replaced after classification",
        "search reports safe requested-root failures through the tool",
        "search probes only starting directory traversal and tolerates a long probe path",
        "search distinguishes root stream failures from child lookup failures",
        "file search rejects a parent replaced during open before reading",
        "explicit search checks opened file identity before reading on every platform",
        "explicit file search retains text restrictions and output limits",
        "factory_check exists only for edit with a host callback and returns its diagnostic",
        "SDK loads exactly the allowed tools and does not discover resources",
        "a refresh another request already completed is a no-change, not an error",
        "a refresh still stores only a complete OpenAI OAuth credential",
        "missing OAuth and stored API keys are rejected even if an API key is in the environment",
        "a session executes worktree reads and authoritative result lookups before its final verdict",
        "only the final completed message is returned, and usage includes cache exactly once",
        "workspace failures carry an allowlisted outcome, never the requested path or contents",
        "a failed tool logs the reason the tool gave, on one bounded line",
        "a provider request that fails for a passing reason is run again, and each failure is logged",
        "a provider request that keeps failing ends the step after three retries with the reason logged once",
        "a failure that a retry cannot cure is not run again",
        "the logged provider reason is one bounded line without credentials, e-mail addresses or local paths",
        "rate limits are distinct from authentication and exhausted quota",
        "test result lookup is opt-in read-only and cannot select another run or execute tests"
    ];

    internal static IReadOnlyList<string> Validate(IReadOnlyCollection<string> required,
        IEnumerable<PiWorkerCaseResult> results, int processExitCode, bool isWindows)
    {
        var errors = new List<string>();
        if (processExitCode != 0)
            errors.Add(NodeExitFailure(processExitCode));
        var observed = new Dictionary<string, PiWorkerCaseResult>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            if (string.IsNullOrWhiteSpace(result.Name) || !new[] { "passed", "failed", "skipped" }.Contains(result.Status, StringComparer.Ordinal))
            {
                errors.Add($"Malformed Node test result for '{Bound(result.Name)}'; expected a named passed, failed, or skipped result.");
                continue;
            }
            if (!observed.TryAdd(result.Name, result)) errors.Add($"Duplicate Node test result '{Bound(result.Name)}'.");
        }
        if (observed.Count == 0) errors.Add("Node test run produced no valid case results; verify Node test discovery and reporter output.");
        foreach (var name in required)
        {
            if (!observed.TryGetValue(name, out var result))
            {
                errors.Add($"Required Node case '{Bound(name)}' is missing; restore discovery or register the correct required name.");
                continue;
            }
            if (result.Status == "failed") errors.Add($"Required Node case '{Bound(name)}' failed: {Bound(result.Detail)}");
        }
        foreach (var result in observed.Values.Where(r => r.Status == "skipped" && !(isWindows && WindowsExclusions.ContainsKey(r.Name)))
                     .OrderBy(r => r.Name, StringComparer.Ordinal))
            errors.Add($"Node case '{Bound(result.Name)}' was unexpectedly skipped; required cases must execute.");
        foreach (var result in observed.Values.Where(r => r.Status == "failed" && !required.Contains(r.Name)))
            errors.Add($"Unregistered Node case '{Bound(result.Name)}' failed: {Bound(result.Detail)}");
        return errors;
    }

    internal static IReadOnlyList<PiWorkerCaseResult> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var results = new List<PiWorkerCaseResult>();
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("tests", out var tests) || tests.ValueKind != JsonValueKind.Array)
            throw new FormatException("Node test report must contain a tests array.");
        foreach (var test in tests.EnumerateArray())
        {
            if (test.ValueKind != JsonValueKind.Object || !test.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || !test.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                throw new FormatException("Node test report contains a malformed test entry.");
            results.Add(new PiWorkerCaseResult(name.GetString()!, status.GetString()!, test.TryGetProperty("error", out var error) ? error.ToString() : null));
        }
        return results;
    }

    internal static IReadOnlyList<string> ValidateReport(string json, int exitCode, bool isWindows) =>
        Validate(RequiredCases, Parse(json), exitCode, isWindows);

    // A missing exit code means the executable never started, not that it ran and failed.
    internal sealed record ProcessResult(int? ExitCode, string StandardOutput = "", string StandardError = "");
    internal static string NodeExecutable => Environment.GetEnvironmentVariable("NODE_EXE") ?? "node";
    internal delegate ProcessResult ProcessProbe(string executable, string arguments);

    internal static IReadOnlyList<string> CheckPrerequisites(ProcessProbe run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var node = Probe(run, "node", "--version");
        if (node is null) return [PrerequisiteFailure("node --version", "Node is unavailable or returned an error")];
        var version = node.Trim();
        if (version.StartsWith('v')) version = version[1..];
        // npm's >=22.19.0 engine range requires a release; prereleases are not equivalent.
        if (version.Contains('-', StringComparison.Ordinal) || !Version.TryParse(version, out var parsed) || parsed < new Version(22, 19, 0))
            return [PrerequisiteFailure("Node version", $"found '{node.Trim()}'; Node >=22.19.0 is required")];
        var npm = Probe(run, "npm", "--version");
        if (npm is null) return [PrerequisiteFailure("npm --version", "npm is unavailable or returned an error")];
        return [];
    }

    internal static Task<ProcessResult> RunOfflineInstall(string directory, string cacheDirectory)
    {
        string[] arguments = ["ci", "--offline", "--ignore-scripts", "--no-audit", "--no-fund",
            "--cache", Path.GetFullPath(cacheDirectory), "--loglevel=error"];
        var npmCli = Environment.GetEnvironmentVariable("NPM_CLI_JS");
        if (OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(npmCli))
        {
            // The standard npm.cmd shim's JS entry point can run directly under Node.
            // This avoids relying on shell execution or cmd.exe argument parsing.
            npmCli = Environment.GetEnvironmentVariable("PATH")?
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => Path.Combine(path.Trim('"'), "node_modules", "npm", "bin", "npm-cli.js"))
                .FirstOrDefault(File.Exists);
            if (npmCli is null)
                return Task.FromResult(new ProcessResult(null, StandardError:
                    "npm-cli.js was not found on PATH. Install npm with Node or set NPM_CLI_JS to its full path."));
        }
        return string.IsNullOrWhiteSpace(npmCli)
            ? RunProcess("npm", arguments, directory, "npm ci --offline", TimeSpan.FromSeconds(30))
            : RunProcess(NodeExecutable, [Path.GetFullPath(npmCli), .. arguments], directory, "npm ci --offline", TimeSpan.FromSeconds(30));
    }

    private static async Task<ProcessResult> RunProcess(string executable, IReadOnlyList<string> arguments,
        string directory, string stage, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process? started;
        try { started = Process.Start(start); }
        catch (Win32Exception ex) { return new(null, StandardError: $"Could not start '{executable}': {ex.Message}"); }
        if (started is null) return new(null, StandardError: $"Could not start '{executable}'.");
        using var process = started;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var exit = process.WaitForExitAsync();
        try
        {
            await Task.WhenAll(exit, stdout, stderr).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit(5000);
            }
            throw new TimeoutException(PrerequisiteFailure(stage, $"timed out after {timeout.TotalSeconds} seconds"));
        }
        return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    internal static async Task<IReadOnlyList<string>> RunSuiteReport(string executable, IReadOnlyList<string> arguments,
        string directory, bool isWindows, TimeSpan timeout)
    {
        var result = await RunProcess(executable, arguments, directory, "Node test process", timeout).ConfigureAwait(false);
        return ValidateProcessReport(result, isWindows);
    }

    internal static IReadOnlyList<string> ValidateOfflineInstall(ProcessResult result)
    {
        if (result.ExitCode is null)
            return [PrerequisiteFailure("npm ci --offline startup", result.StandardError)];
        if (result.ExitCode == 0) return [];

        // Keep the cache diagnosis and recovery visible even if npm emits long stderr lines.
        var cacheMiss = result.StandardError.Contains("ENOTCACHED", StringComparison.OrdinalIgnoreCase);
        var detail = cacheMiss ? "ENOTCACHED; prewarm the trusted npm cache for this user. " : "";
        return [PrerequisiteFailure("npm ci --offline", $"offline install exited with code {result.ExitCode}: {detail}{result.StandardError}")];
    }

    internal static IReadOnlyList<string> ValidateProcessReport(ProcessResult result, bool isWindows)
    {
        if (result.ExitCode is not int exitCode)
            return [PrerequisiteFailure("Node test process startup", result.StandardError)];
        try { return ValidateReport(result.StandardOutput, exitCode, isWindows); }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            var reportFailure = PrerequisiteFailure("Node test report", ex.Message);
            return exitCode == 0 ? [reportFailure] : [NodeExitFailure(exitCode), reportFailure];
        }
    }

    private static string NodeExitFailure(int exitCode) =>
        $"Node test process exited with code {exitCode}; investigate the worker test output.";

    private static string? Probe(ProcessProbe run, string executable, string arguments)
    {
        try
        {
            var result = run(executable, arguments);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput) ? result.StandardOutput : null;
        }
        catch { return null; }
    }

    internal static string PrerequisiteFailure(string stage, string detail) =>
        $"Pi worker gate {Bound(stage)} prerequisite failed: {Bound(detail)}. Prepare Node/npm and the trusted offline npm cache, then retry.";

    private static string Bound(string? value) => string.IsNullOrEmpty(value) ? "(no detail)" : value.Length <= 300 ? value : value[..300] + "…";
}
