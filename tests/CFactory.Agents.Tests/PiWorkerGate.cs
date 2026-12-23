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
        "existing test sources resist blind replacement and destructive edits before truncation",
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
        "production OAuth session sends the stored access token through the real Responses transport",
        "production OAuth session abort reaches an outstanding Responses transport",
        "request-inactivity: real Responses session transport times out, resets, cancels and disposes",
        "request-inactivity: composed Responses completion and error isolate requests",
        "request-inactivity: SDK factory_check execution outlasts the request deadline",
        "request-inactivity: actual local completions session remains unsupported",
        "request-inactivity: stopped or disposed request cannot affect a subsequent request",
        "request-inactivity: composed Responses retry backoff has no request timer",
        "request-inactivity: confirmed progress resets only its request deadline",
        "request-inactivity: completion, disposal and external abort fence late timers and progress",
        "request-inactivity: stale reset callback cannot cancel; timeout wins once",
        "request-inactivity: progress at an already elapsed deadline cannot revive a request",
        "request-inactivity: zero and unsupported never schedule or abort; already aborted stays terminal",
        "request-inactivity: invalid configuration is rejected",
        "local checks and runs reject mismatches and invalid loopback configurations before opening a runtime",
        "local readiness is offline; a real Pi chat completion streams a scoped worktree tool round trip",
        "local inference never follows redirects and reports the local provider on failure",
        "a refresh another request already completed is a no-change, not an error",
        "a refresh still stores only a complete OpenAI OAuth credential",
        "missing OAuth and stored API keys are rejected even if an API key is in the environment",
        "a session executes worktree reads and authoritative result lookups before its final verdict",
        "only the final completed message is returned, and usage includes cache exactly once",
        "workspace failures carry an allowlisted outcome, never the requested path or contents",
        "a failed tool logs the reason the tool gave, on one bounded line",
        "run heartbeat follows the configured interval and stops at termination",
        "overlapping tool calls close independently on success failure and cancellation",
        "tool activity is bounded and excludes argument and result sentinels",
        "provider wait stream and backoff reflect observed signals",
        "provider activity flood retains bounded metadata and no private payloads",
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
    internal delegate Task<ProcessResult> ProcessProbe(string executable, string arguments);

    internal static async Task<IReadOnlyList<string>> CheckPrerequisites(ProcessProbe run)
    {
        var node = await Probe(run, "node", "--version");
        if (node.ExitCode != 0 || string.IsNullOrWhiteSpace(node.StandardOutput))
            return [PrerequisiteFailure("node --version", $"Node is unavailable or returned an error: {node.StandardError}")];
        var version = node.StandardOutput.Trim();
        if (version.StartsWith('v')) version = version[1..];
        // npm's >=22.19.0 engine range requires a release; prereleases are not equivalent.
        if (version.Contains('-', StringComparison.Ordinal) || !Version.TryParse(version, out var parsed) || parsed < new Version(22, 19, 0))
            return [PrerequisiteFailure("Node version", $"found '{node.StandardOutput.Trim()}'; Node >=22.19.0 is required")];
        var npm = await Probe(run, "npm", "--version");
        if (npm.ExitCode != 0 || string.IsNullOrWhiteSpace(npm.StandardOutput))
            return [PrerequisiteFailure("npm --version", $"npm is unavailable or returned an error: {npm.StandardError}")];
        return [];
    }

    internal static string DefaultCacheDirectory(string home, string? localAppData, bool isWindows) =>
        isWindows
            ? Path.Combine(string.IsNullOrEmpty(localAppData) ? Path.Combine(home, "AppData", "Local") : localAppData, "npm-cache")
            : Path.Combine(home, ".npm");

    internal static string CacheDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("npm_config_cache");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? DefaultCacheDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable("LOCALAPPDATA"),
            OperatingSystem.IsWindows()) : configured);
    }

    internal static Task<ProcessResult> RunOfflineInstall(string directory, string cacheDirectory) =>
        RunNpm(["ci", "--offline", "--ignore-scripts", "--no-audit", "--no-fund", "--no-update-notifier",
            "--cache", Path.GetFullPath(cacheDirectory), "--logs-dir", Path.Combine(directory, ".gate-temp", "npm-logs"),
            "--loglevel=error"], directory, "npm ci --offline", TimeSpan.FromMinutes(2));

    private static Task<ProcessResult> RunNpm(string[] arguments, string directory, string stage, TimeSpan timeout)
    {
        arguments = [..arguments, "--userconfig", Path.Combine(directory, ".gate-user-npmrc"),
            "--globalconfig", Path.Combine(directory, ".gate-global-npmrc")];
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
            ? RunProcess("npm", arguments, directory, stage, timeout)
            : RunProcess(NodeExecutable, [Path.GetFullPath(npmCli), .. arguments], directory, stage, timeout);
    }

    internal static async Task<ProcessResult> RunProcess(string executable, IReadOnlyList<string> arguments,
        string directory, string stage, TimeSpan timeout)
    {
        var windows = OperatingSystem.IsWindows();
        if (!windows && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The Pi worker gate requires Windows jobs or a Linux child subreaper.");
        var launcher = Path.Combine(AppContext.BaseDirectory, windows ? "PiWorkerGateLaunch.cjs" : "PiWorkerGateLaunch.py");
        var temp = Directory.CreateDirectory(Path.Combine(directory, ".gate-temp")).FullName;
        var startupError = Path.Combine(temp, $"startup-{Guid.NewGuid():N}");
        var start = new ProcessStartInfo(windows ? executable : "python3")
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string[] invocation = windows
            ? ["--require", launcher, .. arguments]
            : ["-I", "-S", launcher, startupError, executable, .. arguments];
        foreach (var argument in invocation) start.ArgumentList.Add(argument);

        // Tool lookup and OS process plumbing only. Never inherit provider credentials,
        // Node preload options, npm config, or a live Pi profile.
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "ComSpec", "PATHEXT" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        var home = Directory.CreateDirectory(Path.Combine(directory, ".gate-home")).FullName;
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME" })
            start.Environment[key] = home;
        foreach (var key in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[key] = temp;
        start.StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        Process? started;
        try { started = Process.Start(start); }
        catch (Win32Exception ex) { return new(null, StandardError: $"Could not start '{executable}': {ex.Message}"); }
        if (started is null) return new(null, StandardError: $"Could not start '{executable}'.");
        using var process = started;
        using var deadline = new CancellationTokenSource(timeout);
        ProcessContainment? containment = null;
        var drained = false;
        var outputTail = new System.Text.StringBuilder();
        var errorTail = new System.Text.StringBuilder();
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        Task? exited = null;
        Task? jobEmpty = null;
        try
        {
            stderr = CaptureOutput(process.StandardError, errorTail, deadline.Token);
            if (windows) containment = ProcessContainment.AttachWindowsJob(process);

            // Use the raw stream so no encoding preamble precedes the release byte.
            await process.StandardInput.BaseStream.WriteAsync("1"u8.ToArray(), deadline.Token).ConfigureAwait(false);
            if (windows) process.StandardInput.Close();
            stdout = CaptureOutput(process.StandardOutput, outputTail, deadline.Token);
            exited = process.WaitForExitAsync(deadline.Token);
            jobEmpty = containment?.WaitForWindowsJobToEmpty(deadline.Token) ?? Task.CompletedTask;
            await Task.WhenAll(exited, stdout, stderr, jobEmpty).WaitAsync(deadline.Token).ConfigureAwait(false);
            drained = true;
            if (!windows && File.Exists(startupError))
                return new(null, StandardError: $"Could not start '{executable}': {File.ReadAllText(startupError)}");
            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Capture before stage cleanup removes npm's logs. Task status separates a
            // running root from descendants holding pipes or the Windows job open.
            string Tail(System.Text.StringBuilder buffer)
            {
                lock (buffer) return buffer.ToString();
            }
            var details = $"timed out after {timeout.TotalSeconds} seconds; " +
                $"process-exited={process.HasExited}; stdout-drained={stdout?.IsCompletedSuccessfully == true}; " +
                $"stderr-drained={stderr?.IsCompletedSuccessfully == true}; job-empty={jobEmpty?.IsCompletedSuccessfully == true}";
            throw new TimeoutException(PrerequisiteFailure(stage, details) +
                $"\nstdout tail: {Tail(outputTail)}\nstderr tail: {Tail(errorTail)}\nnpm log tail: {NpmLogTail(temp)}");
        }
        catch (Win32Exception ex) when (windows)
        {
            return new(null, StandardError: $"{ex.Message} (OS error {ex.NativeErrorCode}). Ensure the test host permits a nested job.");
        }
        finally
        {
            // The Linux supervisor reaps its entire tree before exiting on control pipe EOF.
            await deadline.CancelAsync().ConfigureAwait(false);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (!windows)
                {
                    process.StandardInput.Close();
                    await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                    if (!drained && File.Exists(startupError))
                        throw new IOException($"Linux worker supervision failed: {File.ReadAllText(startupError)}");
                }
                using (containment)
                    if (!drained && containment is not null)
                        await containment.StopWindowsJob(cleanup.Token).ConfigureAwait(false);
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                }
                File.Delete(startupError);
            }
        }
    }

    private static async Task<string> CaptureOutput(StreamReader reader, System.Text.StringBuilder tail, CancellationToken token)
    {
        var output = new System.Text.StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            output.Append(buffer, 0, count);
            lock (tail)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096);
            }
        }
        return output.ToString();
    }

    private static string NpmLogTail(string temp)
    {
        try
        {
            var logs = Path.Combine(temp, "npm-logs");
            if (!Directory.Exists(logs)) return "(none)";
            var latest = new DirectoryInfo(logs).EnumerateFiles("*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (latest is null) return "(none)";
            using var stream = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 4096) stream.Seek(-4096, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "(unavailable)";
        }
    }

    internal const string Reporter = "PiWorkerGateReporter.mjs";
    private static readonly string[] WorkerInputs = ["package.json", "package-lock.json", "worker.mjs", "events.mjs",
        "session.mjs", "workspace.mjs", "activity.mjs", "request-inactivity.mjs", "request-inactivity.test.mjs", "worker.test.mjs", "test-results.test.mjs"];
    private static readonly EnumerationOptions WorkerSourceEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private static IEnumerable<string> WorkerCodeFiles(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", WorkerSourceEntries))
        {
            if (entry is DirectoryInfo)
            {
                if (entry.Name is "node_modules" or ".git") continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Worker directory '{entry.FullName}' is a link; the gate cannot verify its inputs.");
                foreach (var file in WorkerCodeFiles(entry.FullName)) yield return file;
            }
            else if (entry.Extension.ToLowerInvariant() is ".js" or ".mjs" or ".cjs" or ".ts" or ".mts" or ".cts")
                yield return entry.FullName;
        }
    }

    internal static string CreateStage(string? runnerTemp)
    {
        if (string.IsNullOrWhiteSpace(runnerTemp))
            return Directory.CreateTempSubdirectory("pi-worker-gate-").FullName;
        if (!Path.IsPathFullyQualified(runnerTemp))
            throw new ArgumentException("RUNNER_TEMP must be an absolute directory path.", nameof(runnerTemp));
        return Directory.CreateDirectory(Path.Combine(runnerTemp, $"pi-worker-gate-{Guid.NewGuid():N}")).FullName;
    }

    internal static async Task<T> InStagedWorker<T>(string source, Func<string, Task<T>> run)
    {
        // Only this fixture needs runner-local extraction storage. Do not change
        // TEMP/TMP globally: other tests depend on their original volume semantics.
        var stage = CreateStage(Environment.GetEnvironmentVariable("RUNNER_TEMP"));
        try
        {
            // Copy only registered checkout inputs; never silently omit executable files
            // that standalone Node discovery could load, including files under test/.
            foreach (var file in WorkerCodeFiles(source))
            {
                var relative = Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/');
                if (!WorkerInputs.Contains(relative, StringComparer.Ordinal))
                    throw new InvalidDataException($"Worker source '{relative}' is not registered in the Pi worker gate. " +
                        "Add the tracked file to WorkerInputs and register any required test names before verification.");
            }
            foreach (var file in WorkerInputs)
            {
                var input = Path.Combine(source, file);
                if (File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Worker input '{file}' must be a regular checkout file, not a link.");
                var target = Path.Combine(stage, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(input, target);
            }
            File.Copy(Path.Combine(AppContext.BaseDirectory, Reporter), Path.Combine(stage, Reporter));
            return await run(stage).ConfigureAwait(false);
        }
        finally
        {
            DeleteStage(stage);
        }
    }

    private static void DeleteStage(string stage)
    {
        // Windows may briefly retain handles to files a terminated descendant had
        // open. Retry boundedly after process containment has been disposed.
        IOException? last = null;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                Directory.Delete(stage, recursive: true);
                return;
            }
            catch (IOException ex) when (attempt < 29)
            {
                last = ex;
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException ex) when (attempt < 29)
            {
                last = new IOException(ex.Message, ex);
                Thread.Sleep(100);
            }
        }
        if (Directory.Exists(stage)) throw new IOException($"Could not remove private Pi worker stage '{stage}'.", last);
    }

    internal static string CandidateSource()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "CFactory.slnx")))
                return Path.Combine(current.FullName, "src", "CFactory.Agents", "pi-worker");
        throw new DirectoryNotFoundException("Could not locate candidate checkout from test assembly.");
    }

    internal sealed record CandidateRun(IReadOnlyList<PiWorkerCaseResult> Cases, IReadOnlyList<string> Errors);

    internal static Task<CandidateRun> RunCandidateTests(string directory, bool isWindows) =>
        RunReportedTests(NodeExecutable, ["--test", $"--test-reporter=./{Reporter}"], directory, isWindows, TimeSpan.FromMinutes(2));

    internal static async Task<CandidateRun> RunReportedTests(string executable, IReadOnlyList<string> arguments,
        string directory, bool isWindows, TimeSpan timeout)
    {
        var result = await RunProcess(executable, arguments, directory, "Node test process", timeout).ConfigureAwait(false);
        return ReadProcessReport(result, isWindows);
    }

    internal static async Task<IReadOnlyList<string>> RunSuiteReport(string executable, IReadOnlyList<string> arguments,
        string directory, bool isWindows, TimeSpan timeout) =>
        (await RunReportedTests(executable, arguments, directory, isWindows, timeout).ConfigureAwait(false)).Errors;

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

    private static CandidateRun ReadProcessReport(ProcessResult result, bool isWindows)
    {
        if (result.ExitCode is not int exitCode)
            return new([], [PrerequisiteFailure("Node test process startup", result.StandardError)]);
        try
        {
            var cases = Parse(result.StandardOutput);
            return new(cases, Validate(RequiredCases, cases, exitCode, isWindows));
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            var reportFailure = PrerequisiteFailure("Node test report", $"{ex.Message} {result.StandardError}");
            return new([], exitCode == 0 ? [reportFailure] : [NodeExitFailure(exitCode), reportFailure]);
        }
    }

    private static string NodeExitFailure(int exitCode) =>
        $"Node test process exited with code {exitCode}; investigate the worker test output.";

    private static async Task<ProcessResult> Probe(ProcessProbe run, string executable, string arguments)
    {
        try { return await run(executable, arguments); }
        catch (FileNotFoundException ex) { return new(null, StandardError: ex.Message); }
    }

    internal static Task<IReadOnlyList<string>> CheckPrerequisites(string directory) =>
        CheckPrerequisites((executable, argument) => executable == "node"
            // '--version' exits before Node runs preloads; print the same version after the launch barrier.
            ? RunProcess(NodeExecutable, ["-p", "process.version"], directory, "node --version", TimeSpan.FromSeconds(10))
            : RunNpm([argument], directory, "npm --version", TimeSpan.FromSeconds(10)));

    internal static string PrerequisiteFailure(string stage, string detail) =>
        $"Pi worker gate {Bound(stage)} prerequisite failed: {Bound(detail)}. Prepare Node/npm and the trusted offline npm cache, then retry.";

    private static string Bound(string? value) => string.IsNullOrEmpty(value) ? "(no detail)" : value.Length <= 300 ? value : value[..300] + "…";
}
