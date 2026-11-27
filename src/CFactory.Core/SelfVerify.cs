namespace CFactory.Core;

/// <summary>A verify command that is not offered to the implement agent, with the reason.</summary>
public sealed record RefusedCommand(string Name, string Reason);

/// <summary>The verify commands the implement agent may run: command lines offered, and commands refused.</summary>
public sealed record SelfVerifySelection(IReadOnlyList<string> Offered, IReadOnlyList<RefusedCommand> Refused,
    int? MaxTimeoutMinutes = null)
{
    private const string UnsafeCharacters = " \"'`$;&|<>()";

    public static SelfVerifySelection Select(IReadOnlyList<VerifyCommand> verify, bool selfVerify)
    {
        if (!selfVerify) return new SelfVerifySelection([], []);

        var offered = new List<string>();
        var refused = new List<RefusedCommand>();
        int? maxTimeout = null;
        foreach (var command in verify)
        {
            if (command.Env.Count > 0)
                refused.Add(new RefusedCommand(command.Name, "has env"));
            else if (IsUnsafe(command.Command) || command.Args.Any(IsUnsafe))
                refused.Add(new RefusedCommand(command.Name, "unsafe characters"));
            else
            {
                offered.Add(string.Join(' ', command.Args.Prepend(command.Command)));
                maxTimeout = Math.Max(maxTimeout ?? 0, command.TimeoutMinutes);
            }
        }
        return new SelfVerifySelection(offered, refused, maxTimeout);
    }

    private static bool IsUnsafe(string text) => text.AsSpan().IndexOfAny(UnsafeCharacters) >= 0;
}
