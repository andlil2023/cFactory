namespace CFactory.Core;

/// <summary>
/// The agent edits the worktree with file tools only. <paramref name="verify"/> are the commands the factory runs
/// after each attempt; the prompt lists them so the agent knows what will be judged.
/// </summary>
public sealed class ImplementStep(IReadOnlyList<IAttemptCheck> checks, IReadOnlyList<VerifyCommand>? verify = null) : IAgentStep
{
    public string Name => "implement";
    public string Role => "implement";
    public ToolProfile Tools => ToolProfile.WorktreeEdit;
    public IReadOnlyList<IAttemptCheck> Checks { get; } = checks;
    public IReadOnlyList<VerifyCommand> Verify { get; } = verify ?? [];

    public string BuildPrompt(Run run, IReadOnlyList<AttemptFeedback> previousAttempts)
    {
        var nl = Environment.NewLine;
        var prompt =
            "Implement the PBI below in the current directory. " +
            "Change only files in this directory. Do not run git or any other command. " +
            "When you are done, finish with a short summary of what you changed." +
            nl + nl +
            VerifySection(nl) +
            "<pbi>" + nl +
            // The snapshot cannot close the block early; the stored snapshot (and its hash) is never changed.
            run.Snapshot.Text.Replace("</pbi>", @"<\/pbi>", StringComparison.Ordinal) + nl +
            "</pbi>";

        if (previousAttempts.Count == 0) return prompt;

        return prompt + nl + nl +
            "Earlier attempts at this PBI were rejected; the feedback below says why. Address it in this attempt." +
            nl + nl +
            "<previous_attempts>" + nl +
            AttemptFeedback.ToJsonArray(previousAttempts) + nl +
            "</previous_attempts>";
    }

    /// <summary>Empty without verify commands; else the sentence, one line per command and a blank line.</summary>
    private string VerifySection(string nl) => Verify.Count == 0
        ? ""
        : "After you finish, the factory runs these commands in this directory; the attempt is accepted only if all succeed:" +
          nl + string.Join(nl, Verify.Select(v => $"- {v.Name}: {string.Join(" ", [v.Command, .. v.Args])}")) + nl + nl;
}
