namespace CFactory.Agents.Tests;

public class ClaudeStreamParserTests
{
    private static IReadOnlyList<ClaudeEvent> ParseSample(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Samples", name))
            .SelectMany(ClaudeStreamParser.ParseLine)
            .ToList();

    [Fact]
    public void Success_sample_yields_text_then_result()
    {
        var events = ParseSample("sample-success.jsonl");

        var texts = events.OfType<ClaudeOutput>().Where(e => e.Output.Kind == "text").ToList();
        Assert.Contains(texts, t => t.Output.Text.Contains("ready"));
        var result = Assert.Single(events.OfType<ClaudeResult>());
        Assert.False(result.IsError);
        Assert.True(result.InputTokens > 0);
        Assert.True(result.OutputTokens > 0);
        Assert.IsType<ClaudeResult>(events[^1]);
    }

    [Fact]
    public void Failure_sample_yields_error_result()
    {
        var events = ParseSample("sample-failure.jsonl");

        var result = Assert.Single(events.OfType<ClaudeResult>());
        Assert.True(result.IsError);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorText));
    }

    [Fact]
    public void Failure_sample_assistant_text_is_marked_as_error_output()
    {
        var events = ParseSample("sample-failure.jsonl");

        Assert.Contains(events.OfType<ClaudeOutput>(), e => e.Output.Kind == "error");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"type\":\"future_thing\"}")]
    [InlineData("{")]
    [InlineData("[1,2]")]
    [InlineData("{\"type\":\"assistant\",\"message\":{\"content\":\"not an array\"}}")]
    public void Garbage_lines_are_skipped(string line)
    {
        Assert.Empty(ClaudeStreamParser.ParseLine(line));
    }

    [Fact]
    public void Tool_use_block_maps_to_tool_output()
    {
        const string line = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Read\",\"input\":{\"file_path\":\"a.txt\"}}]}}";

        var output = Assert.Single(ClaudeStreamParser.ParseLine(line).OfType<ClaudeOutput>()).Output;

        Assert.Equal("tool", output.Kind);
        Assert.Contains("Read", output.Text);
    }

    [Fact]
    public void Init_event_maps_to_system_output()
    {
        var events = ParseSample("sample-success.jsonl");

        Assert.Contains(events.OfType<ClaudeOutput>(), e => e.Output.Kind == "system");
    }

    [Fact]
    public void Token_usage_includes_cache_tokens()
    {
        const string line = "{\"type\":\"result\",\"is_error\":false,\"result\":\"x\",\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":10,\"cache_read_input_tokens\":100,\"output_tokens\":7}}";

        var result = Assert.IsType<ClaudeResult>(Assert.Single(ClaudeStreamParser.ParseLine(line)));

        Assert.Equal(112, result.InputTokens);
        Assert.Equal(7, result.OutputTokens);
    }
}
