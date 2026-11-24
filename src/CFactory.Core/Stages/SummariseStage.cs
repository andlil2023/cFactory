namespace CFactory.Core;

public sealed class SummariseStage : IStage
{
    public string Name => "summarise";
    public string Role => "summarise";

    public string BuildPrompt(Run run) =>
        "Summarise the PBI below in at most five lines, then list its acceptance criteria as you find them. " +
        "Do not propose any changes." +
        Environment.NewLine + Environment.NewLine +
        "<pbi>" + Environment.NewLine +
        run.Snapshot.Text + Environment.NewLine +
        "</pbi>";
}
