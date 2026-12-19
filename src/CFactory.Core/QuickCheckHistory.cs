using System.Text.RegularExpressions;

namespace CFactory.Core;

// One implementation dispatch only. Capture host observations, never a worker's description of a check.
internal sealed class QuickCheckHistory
{
    private readonly Lock sync = new();
    private int latest;
    private string? failure;

    internal string? Failure { get { lock (sync) return failure; } }

    internal int Started()
    {
        lock (sync)
        {
            failure = null;
            return ++latest;
        }
    }

    internal void Failed(int sequence, string name, int? exit, IEnumerable<string> tail)
    {
        // Never persist raw output, test arguments, messages, paths, or expected/actual values.
        string? method = null, assertion = null, location = null, compiler = null;
        foreach (var line in tail)
        {
            var test = Regex.Match(line, @"^\s*Failed\s+([A-Za-z_]\w*(?:\.\w+)+)(?=[ (]|$)", RegexOptions.ECMAScript);
            if (test.Success)
            {
                if (method is not null) break;
                if (test.Groups[1].Length <= 200) method = test.Groups[1].Value;
                continue;
            }
            var code = Regex.Match(line, @"\berror (CS[0-9]{4}):");
            if (code.Success) compiler ??= code.Groups[1].Value;
            if (method is null) continue;
            var error = Regex.Match(line, @"^\s*(Assert\.[A-Za-z]{1,48})\(\) Failure");
            if (error.Success) assertion ??= error.Groups[1].Value;
            var frame = Regex.Match(line, @"[\\/]([A-Za-z0-9_.-]{1,100}\.cs):line ([0-9]{1,7})\s*$");
            if (frame.Success) location ??= $"{frame.Groups[1].Value}:{frame.Groups[2].Value}";
        }
        var status = exit is null ? "timed out" : $"failed (exit {exit})";
        var markers = string.Join(" ", new[] { compiler, method, assertion, location }.OfType<string>());
        lock (sync)
        {
            if (sequence == latest)
                failure = $"Historical exploratory check {name} {status}. {markers} Not authoritative; candidate may have changed. Recheck before relying on it.";
        }
    }
}
