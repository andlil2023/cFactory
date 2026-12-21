using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CFactory.Core;

namespace CFactory.Agents;

/// <summary>Runs the pinned Pi SDK worker as a subprocess. Prompts and paths go over stdin, never the command line.</summary>
public sealed class PiAgentRunner(string nodePath, string stateDirectory, int heartbeatIntervalSeconds = 15,
    IReadOnlyList<LocalPiProvider>? localProviders = null) : IAgentRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly string[] ChildEnvironment =
        ["SystemRoot", "WINDIR", "SystemDrive", "TEMP", "TMP", "TMPDIR", "LOCALAPPDATA", "APPDATA", "USERPROFILE", "HOME"];

    public static string FactoryPiDirectory(string stateDirectory) => Path.GetFullPath(Path.Combine(stateDirectory, "pi"));
    private string AgentDirectory => Path.Combine(FactoryPiDirectory(stateDirectory), "agent");
    private string WorkerPath => Path.Combine(FactoryPiDirectory(stateDirectory), "worker", "worker.mjs");

    private LocalPiProvider? ProviderFor(string model) =>
        localProviders?.SingleOrDefault(p => p.QualifiedId == model);

    public async Task<AgentResult> CheckAsync(IEnumerable<string> models, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            // Never mix the OpenAI OAuth runtime and a loopback provider in the same process.
            AgentResult? result = null;
            foreach (var group in models.GroupBy(ProviderFor))
            {
                if (group.Key is null && group.Any(id => id.Contains('/')))
                    return Failure("Unknown local Pi model. Check pi.localProviders.");
                result = await InvokeAsync(new { command = "check", agentDirectory = AgentDirectory,
                    models = group.ToArray(), localProvider = group.Key }, _ => Task.CompletedTask, timeout.Token);
                if (!result.Success) return result;
            }
            return result ?? Failure("No Pi models configured.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("Worker readiness check timed out. Check the Pi worker installation and auth profile.");
        }
    }

    public async Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct)
    {
        var tools = request.Tools switch
        {
            ToolProfile.None => "none",
            ToolProfile.WorktreeRead => "read",
            ToolProfile.WorktreeEdit => "edit",
            _ => null,
        };
        if (tools is null || request.AllowedCommands.Count != 0 || request.CommandTimeoutMinutes is not null)
            return Failure("Pi does not run shell commands. cFactory runs verification instead.");

        var check = request.RunQuickCheck;
        if (check is not null && (request.Role != "implement" || tools != "edit" || request.QuickCheckNames.Count == 0))
            return Failure("Quick checks require the implementation worktree.");
        var lookup = request.ReadTestResults;
        if (lookup is not null && (request.Role != "review" || tools != "read"))
            return Failure("Test result lookup requires a read-only review request.");
        var localProvider = ProviderFor(request.Model);
        if (localProvider is null && request.Model.Contains('/'))
            return Failure("Unknown local Pi model. Check pi.localProviders.");
        var result = await InvokeAsync(new
        {
            command = "run", agentDirectory = AgentDirectory, request.Model, request.Prompt, localProvider,
            workingDirectory = Path.GetFullPath(request.WorkingDirectory), tools, checks = check is null ? Array.Empty<string>() : request.QuickCheckNames,
            testResults = lookup is not null,
            heartbeatIntervalSeconds = request.PiActivity is null ? (int?)null : heartbeatIntervalSeconds,
        }, onOutput, ct, check, request.RunTrackedQuickCheck, lookup, request.PiActivity);
        if (localProvider is not null && result.FailureOrigin == AgentFailureOrigin.Provider)
            return result with { Error = $"Local Pi request failed for {request.Model}. Check the loopback server and loaded model." };
        return result.Success && string.IsNullOrWhiteSpace(result.FinalText)
            ? result with { Success = false, Error = "Pi stopped without a complete final answer.", FailureOrigin = AgentFailureOrigin.Worker }
            : result;
    }

    private ProcessStartInfo? StartInfo(out string? error)
    {
        error = null;
        if (!File.Exists(WorkerPath))
        {
            error = "Pi worker not installed. Run install.ps1 for the Pi backend.";
            return null;
        }
        var (node, prefix) = ExecutableResolver.Resolve(nodePath);
        if (prefix.Length != 0 || !Path.IsPathFullyQualified(node) || !File.Exists(node))
        {
            error = "Node.js executable not found. Install Node.js 22.19 or newer or set pi.nodePath to the full executable path.";
            return null;
        }
        var info = new ProcessStartInfo(node)
        {
            WorkingDirectory = Path.GetDirectoryName(WorkerPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        info.ArgumentList.Add(WorkerPath);
        // No inherited API key, alternate endpoint, NODE_OPTIONS, proxy, or parent Pi session settings.
        info.Environment.Clear();
        foreach (var name in ChildEnvironment)
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        info.Environment["PI_CODING_AGENT_DIR"] = AgentDirectory;
        info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        return info;
    }

    private async Task<AgentResult> InvokeAsync(object request, Func<AgentOutput, Task> onOutput, CancellationToken ct,
        Func<string, string?, CancellationToken, Task<string>>? check = null, TrackedQuickCheck? trackedCheck = null,
        Func<string, int, CancellationToken, Task<string>>? lookup = null, PiExecutionActivity? activity = null)
    {
        ct.ThrowIfCancellationRequested();
        var info = StartInfo(out var error);
        if (info is null) return Failure(error!);
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return Failure("Could not start the Pi worker.");
        }
        catch (Win32Exception) { return Failure("Could not start Node.js for the Pi worker. Check pi.nodePath."); }

        // Never display SDK stderr: diagnostics can contain provider data. The worker emits safe error codes on stdout.
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        var stdout = PumpAsync(process, onOutput, check, ct, trackedCheck, lookup, activity);
        try
        {
            try
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Json).AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
                if (check is null && lookup is null) process.StandardInput.Close();
            }
            catch (IOException) { /* The worker stopped before reading the full request. */ }

            var result = await stdout;
            await process.WaitForExitAsync(ct);
            await stderr;
            return process.ExitCode != 0
                ? Failure($"Pi worker exited with code {process.ExitCode}. Check the worker installation and Node.js version.")
                : result ?? Failure("Pi worker ended without a result.");
        }
        catch (JsonException) { return Failure("Pi worker sent an invalid protocol message."); }
        finally
        {
            activity?.Close();
            KillTree(process);
            // In particular, never call onOutput after the scheduler has closed the execution.
            try { await Task.WhenAll(stdout, stderr); }
            catch (Exception) { /* The reader failure has already been surfaced, or the run was cancelled. */ }
        }
    }

    private static async Task<AgentResult?> PumpAsync(Process process, Func<AgentOutput, Task> onOutput,
        Func<string, string?, CancellationToken, Task<string>>? check, CancellationToken ct, TrackedQuickCheck? trackedCheck = null,
        Func<string, int, CancellationToken, Task<string>>? lookup = null, PiExecutionActivity? activity = null)
    {
        try
        {
            return await PumpMessagesAsync(process.StandardOutput, process.StandardInput, onOutput, check, ct, trackedCheck, lookup, activity);
        }
        catch
        {
            KillTree(process); // Unblock a stdin write if the child wasn't reading.
            throw;
        }
    }

    internal static async Task<AgentResult?> PumpMessagesAsync(TextReader stdout, TextWriter stdin, Func<AgentOutput, Task> onOutput,
        Func<string, string?, CancellationToken, Task<string>>? check, CancellationToken ct, TrackedQuickCheck? trackedCheck = null,
        Func<string, int, CancellationToken, Task<string>>? lookup = null, PiExecutionActivity? activity = null)
    {
        AgentResult? result = null;
        while (await stdout.ReadLineAsync(ct) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (result is not null)
            {
                if (activity is not null && IsMessage(root, "activity")) continue;
                throw new JsonException();
            }
            if (activity is not null && IsMessage(root, "activity"))
            {
                try { PublishActivity(root, activity); }
                catch (InvalidOperationException) { /* Ignore undecodable optional metadata, never log it. */ }
                continue;
            }
            if (check is not null && IsMessage(root, "check"))
            {
                var reply = await DispatchQuickCheckAsync(root, check, onOutput, ct, trackedCheck);
                await stdin.WriteLineAsync(reply.AsMemory(), ct);
                await stdin.FlushAsync(ct);
                continue;
            }
            if (lookup is not null && IsMessage(root, "test-results"))
            {
                var reply = await DispatchTestResultsAsync(root, lookup, ct);
                await stdin.WriteLineAsync(reply.AsMemory(), ct);
                await stdin.FlushAsync(ct);
                await onOutput(new AgentOutput("system", "authoritative test result lookup completed"));
                continue;
            }
            var message = root.Deserialize<WorkerMessage>(Json);
            if (message is { Type: "output", Kind: "text" or "tool" or "error" or "system", Text: not null })
                await onOutput(new AgentOutput(message.Kind, message.Text) { ToolOutcome = (message.Kind, message.ToolOutcome) switch
                {
                    ("error", "lookup-miss") => WorkspaceToolOutcome.LookupMiss,
                    ("error", "edit-denied") => WorkspaceToolOutcome.EditDenied,
                    _ => null
                } });
            else if (message is { Type: "result", Success: not null })
            {
                result = ToResult(message);
                activity?.Close();
            }
            else throw new JsonException();
        }
        return result;
    }

    private static void PublishActivity(JsonElement root, PiExecutionActivity activity)
    {
        var phase = root.TryGetProperty("phase", out var phaseValue) && phaseValue.ValueKind == JsonValueKind.String
            ? phaseValue.GetString() : null;
        if (!root.TryGetProperty("signal", out var value) || value.ValueKind != JsonValueKind.String) return;
        var signal = value.GetString();
        if (signal == "heartbeat") { activity.Publish(null, signal, null, null); return; }
        if (signal is not ("phase" or "progress")) return;
        if (phase is not ("waiting" or "streaming" or "backoff" or "tools")) phase = null;
        if (signal == "progress" && phase != "streaming") return;
        int? retry = root.TryGetProperty("retry", out var count) && count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt32(out var number) && number >= 0 ? number : null;
        List<string>? tools = null;
        if (root.TryGetProperty("tools", out var names) && names.ValueKind == JsonValueKind.Array && names.GetArrayLength() <= 64)
        {
            tools = [];
            foreach (var item in names.EnumerateArray())
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name is not ("workspace_read" or "workspace_search" or "workspace_list" or "workspace_edit" or
                    "workspace_write" or "factory_check" or "factory_test_results")) { tools = null; break; }
                tools.Add(name);
            }
        }
        if (phase == "tools" && tools is not { Count: > 0 }) phase = null;
        activity.Publish(phase, signal, tools?.AsReadOnly(), retry);
    }

    private static bool IsMessage(JsonElement message, string kind)
    {
        try
        {
            return message.ValueKind == JsonValueKind.Object && message.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.GetString() == kind;
        }
        catch (InvalidOperationException ex)
        {
            // JsonDocument defers decoding escaped strings, which may contain lone surrogates.
            throw new JsonException("Invalid worker message discriminator.", ex);
        }
    }

    internal static async Task<string> DispatchTestResultsAsync(JsonElement message,
        Func<string, int, CancellationToken, Task<string>> lookup, CancellationToken ct)
    {
        string? identity = null;
        var offset = 0;
        try
        {
            var fields = message.EnumerateObject().Select(p => p.Name).ToArray();
            if (fields.Length != fields.Distinct(StringComparer.Ordinal).Count() ||
                fields.Any(f => f is not ("type" or "identity" or "offset")) ||
                !message.TryGetProperty("identity", out var key) || key.ValueKind != JsonValueKind.String ||
                key.GetString() is not { Length: > 0 and <= 1024 } text ||
                message.TryGetProperty("offset", out var page) && (!page.TryGetInt32(out offset) || offset < 0))
                return JsonSerializer.Serialize(new { evidence = "{\"status\":\"invalid-query\"}" }, Json);
            identity = text;
        }
        catch (InvalidOperationException) { }
        var reply = identity is null ? "{\"status\":\"invalid-query\"}" : await lookup(identity, offset, ct);
        return JsonSerializer.Serialize(new { evidence = reply }, Json);
    }

    internal static async Task<string> DispatchQuickCheckAsync(JsonElement message,
        Func<string, string?, CancellationToken, Task<string>> check, Func<AgentOutput, Task> onOutput, CancellationToken ct,
        TrackedQuickCheck? trackedCheck = null)
    {
        var reply = TryReadQuickCheck(message, out var name, out var filter, out var changes)
            ? trackedCheck is not null ? await trackedCheck(name, filter, changes, ct) : await check(name, filter, ct)
            : "Denied: expected only a quick check name and optional test filter.";
        // Only the status is logged; the bounded diagnostic goes back to the current session.
        var newline = reply.IndexOfAny(['\r', '\n']);
        await onOutput(new AgentOutput("system", "quick check: " + (newline < 0 ? reply : reply[..newline])));
        return JsonSerializer.Serialize(new { diagnostic = reply }, Json);
    }

    private static bool TryReadQuickCheck(JsonElement message, out string name, out string? filter, out IReadOnlyList<QuickCheckEdit>? changes)
    {
        name = "";
        filter = null;
        changes = null;
        var hasChanges = false;
        if (message.ValueKind != JsonValueKind.Object) return false;
        var hasType = false;
        try
        {
            foreach (var field in message.EnumerateObject())
            {
                if (field.Name == "changes")
                {
                    if (hasChanges) return false;
                    hasChanges = true;
                    if (field.Value.ValueKind == JsonValueKind.Null) continue;
                    if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() > 128) return false;
                    var edits = new List<QuickCheckEdit>();
                    foreach (var item in field.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 3 ||
                            !item.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                            !item.TryGetProperty("original", out var original) || original.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                            !item.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.String) return false;
                        var p = path.GetString()!;
                        var o = original.GetString();
                        var h = current.GetString()!;
                        if (p.Length is 0 or > 1024 || h.Length != 64 || !h.All(char.IsAsciiHexDigit) ||
                            o is not null && (o.Length != 64 || !o.All(char.IsAsciiHexDigit))) return false;
                        edits.Add(new(p, o, h));
                    }
                    changes = edits;
                    continue;
                }
                if (field.Value.ValueKind != JsonValueKind.String) return false;
                switch (field.Name)
                {
                    case "type" when !hasType && field.Value.ValueEquals("check"):
                        hasType = true;
                        break;
                    case "text" when name.Length == 0 && field.Value.GetString() is { Length: > 0 and <= 64 } text:
                        name = text;
                        break;
                    case "filter" when filter is null:
                        filter = field.Value.GetString();
                        break;
                    default:
                        return false;
                }
            }
        }
        catch (InvalidOperationException) { return false; } // E.g. an unpaired surrogate in an escaped string.
        return hasType && name.Length > 0;
    }

    private static AgentResult ToResult(WorkerMessage m)
    {
        var error = m.Success == true ? null : m.Error switch
        {
            "auth" => "Sign in with ChatGPT in the dedicated Pi profile (pi auth login openai), then try again.",
            "model" => m.Model is { Length: > 0 and <= 128 } && m.Model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
                ? $"OpenAI model '{m.Model}' is unavailable. Check the Pi model configuration and account."
                : "The configured OpenAI model is unavailable. Check the Pi model configuration and account.",
            "rate-limit" => "OpenAI temporarily limited requests.",
            "quota" => "The ChatGPT account or workspace has no available quota. Check its usage or billing settings.",
            "workspace" => "Pi could not open the isolated worktree.",
            "incomplete" => "Pi stopped without a complete final answer.",
            "runtime" => "Pi worker requires Node.js 22.19 or newer.",
            "request" => "Pi worker rejected the request.",
            "provider" => "Pi could not complete the OpenAI request. Check provider availability and the Pi setup.",
            _ => "Pi returned an unrecognized failure. Check the worker and host versions.",
        };
        return new AgentResult(m.Success == true, error, Math.Max(m.InputTokens ?? 0, 0), Math.Max(m.OutputTokens ?? 0, 0),
            m.Success == true ? m.FinalText : null, m.Success == false && m.Error == "rate-limit", m.LimitResetsAt,
            new ExecutionUsage(m.CacheWriteTokens, m.CacheReadTokens, null, m.Turns, null))
        {
            FailureOrigin = m.Success == true ? null : m.Error switch
            {
                "auth" or "model" or "quota" or "rate-limit" or "provider" => AgentFailureOrigin.Provider,
                "workspace" or "incomplete" or "runtime" or "request" => AgentFailureOrigin.Worker,
                _ => AgentFailureOrigin.Unknown
            }
        };
    }

    private static void KillTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private static AgentResult Failure(string error) => new(false, error, 0, 0) { FailureOrigin = AgentFailureOrigin.Worker };

    private sealed record WorkerMessage(string? Type, string? Kind, string? Text, bool? Success, string? Error, string? Model,
        string? FinalText, int? InputTokens, int? OutputTokens, int? CacheWriteTokens, int? CacheReadTokens, int? Turns,
        DateTimeOffset? LimitResetsAt, string? ToolOutcome);
}
