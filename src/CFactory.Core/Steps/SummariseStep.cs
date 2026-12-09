namespace CFactory.Core;

public sealed class SummariseStep : IAgentStep, IPreparesAgentPrompt
{
    public string Name => "summarise";
    public string Role => "summarise";
    public ToolProfile Tools => ToolProfile.None;
    public IReadOnlyList<IAttemptCheck> Checks => [];

    public IReadOnlyList<string> Notes(RunContext context) => [];

    PreparedPrompt IPreparesAgentPrompt.PreparePrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts) =>
        new(BuildPrompt(context, previousAttempts), new PromptPolicy([]));

    public string BuildPrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts) =>
        "Summarise the PBI below in at most five lines, then list its acceptance criteria as you find them. " +
        "Do not propose any changes." +
        Environment.NewLine + Environment.NewLine +
        "<pbi>" + Environment.NewLine +
        context.Run.Snapshot.Text + Environment.NewLine +
        "</pbi>";
}
