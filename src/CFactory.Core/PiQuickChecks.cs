using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Trusted repository configuration, not model-supplied command arguments.</summary>
public sealed record PiQuickCheck(string Project, string Operation = "build", string? Filter = null);

public sealed class PiQuickChecks(IReadOnlyDictionary<string, PiQuickCheck> checks, IWorkspaceProvider workspaces,
    ICommandRunner commands, int maxCalls = RepoConfig.DefaultPiQuickCheckMaxCalls)
{
    public IReadOnlyList<string> Names { get; } = checks.Keys.ToArray();

    public static bool Valid(string name, PiQuickCheck c) => Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,64}\z") &&
        c.Project is { Length: > 0 and <= 256 } && Regex.IsMatch(c.Project, @"\A(?:[A-Za-z0-9_][A-Za-z0-9_. -]*/)*[A-Za-z0-9_][A-Za-z0-9_. -]*\.csproj\z") &&
        (c.Operation == "build" && c.Filter is null || c.Operation == "test" && !string.IsNullOrWhiteSpace(c.Filter) && c.Filter.Length <= 256);

    // A new budget per implementation attempt. These calls never create or replace authoritative VerifyResults.
    public Func<string, string?, CancellationToken, Task<string>> Bind(Workspace workspace)
    {
        const string exhausted = "Denied: no more quick checks are available this attempt. Continue any needed implementation and test edits with the available file tools. Configured authoritative factory verification and review still follow under the normal attempt rules.";
        int calls = 0;
        return async (name, filterOverride, ct) =>
        {
            if (!checks.TryGetValue(name, out var check) || !Valid(name, check)) return "Denied: unknown quick check.";
            if (filterOverride is not null && (check.Operation != "test" || filterOverride.Length > 256 ||
                !Regex.IsMatch(filterOverride, @"\AFullyQualifiedName[~=][A-Za-z0-9._]+\z")))
                return "Denied: filters are only allowed on test checks and must select one FullyQualifiedName.";

            if (Volatile.Read(ref calls) >= maxCalls) return exhausted;
            await workspaces.VerifyAsync(workspace, ct);
            ct.ThrowIfCancellationRequested();
            // Competing valid calls may have used the last slot during workspace validation.
            int used;
            do
            {
                used = Volatile.Read(ref calls);
                if (used >= maxCalls) return exhausted;
            } while (Interlocked.CompareExchange(ref calls, used + 1, used) != used);

            var filter = filterOverride ?? check.Filter;
            var args = new List<string> { check.Operation, "./" + check.Project, "--nologo", "--disable-build-servers" };
            if (filter is not null) args.AddRange(["--filter", filter]);
            var tail = new Queue<string>();
            var clock = Stopwatch.StartNew();
            try
            {
                var result = await commands.RunAsync(new CommandRequest("dotnet", args, workspace.Path, TimeSpan.FromSeconds(90), RequireDirectExecutable: true), line =>
                {
                    if (tail.Count == 80) tail.Dequeue();
                    tail.Enqueue(line.Length <= 500 ? line : line[..500]);
                    return Task.CompletedTask;
                }, ct);
                var status = result.ExitCode switch { 0 => "passed", null => "timed out", _ => $"failed (exit {result.ExitCode})" };
                // JSON strings keep trusted configured filters reversible and on one log line.
                var summary = $"{name}: {status} in {clock.Elapsed.TotalSeconds:F0}s (exploratory, non-authoritative; project={System.Text.Json.JsonSerializer.Serialize(check.Project)}; operation={check.Operation}" +
                    (filter is null ? ")" : $"; filter={System.Text.Json.JsonSerializer.Serialize(filter)})");
                if (result.ExitCode == 0) return summary;
                var lines = tail.ToArray();
                var digest = VerifyOutputDigest.Build(lines, workspace.Path, 3000) ?? string.Join('\n', lines.TakeLast(6));
                return summary + "\n" + digest;
            }
            catch (CommandStartException)
            {
                // No process started, so return the reserved slot to this attempt.
                Interlocked.Decrement(ref calls);
                return $"{name}: could not start dotnet.";
            }
        };
    }
}
