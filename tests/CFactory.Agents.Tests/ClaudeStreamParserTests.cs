using System.Text.Json;
using CFactory.Core;

namespace CFactory.Agents.Tests;

public class ClaudeStreamParserTests
{
    private static IReadOnlyList<ClaudeEvent> ParseSample(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Samples", name))
            .SelectMany(ClaudeStreamParser.ParseLine)
            .ToList();

    private static ClaudeRateLimit? Rl(string line) => ClaudeStreamParser.ParseLine(line).OfType<ClaudeRateLimit>().SingleOrDefault();

    [Fact]
    public void Rate_limit_event_carries_status_and_reset()
    {
        var allowed = Rl("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1764158400,"rateLimitType":"five_hour"}}""");
        Assert.Equal(new ClaudeRateLimit("allowed", 1764158400), allowed);
        var rejected = Rl("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":0}}""");
        Assert.Equal(new ClaudeRateLimit("rejected", 0), rejected);
        var noReset = Rl("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected"}}""");
        Assert.Equal(new ClaudeRateLimit("rejected", null), noReset);
    }

    [Theory]
    [InlineData("""{"type":"rate_limit_event"}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{}}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":"x"}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"status":""")]
    public void Malformed_rate_limit_event_yields_nothing(string line) =>
        Assert.Empty(ClaudeStreamParser.ParseLine(line));

    private static ClaudeResult ParseResultLine(string line) => ClaudeStreamParser.ParseLine(line).OfType<ClaudeResult>().Single();

    [Fact]
    public void Result_carries_cache_split_cost_turns_and_api_duration_and_keeps_the_input_sum()
    {
        var r = ParseResultLine("""
            {"type":"result","is_error":false,"result":"ok","total_cost_usd":0.0421,"num_turns":7,"duration_api_ms":12345,
             "usage":{"input_tokens":10,"cache_creation_input_tokens":200,"cache_read_input_tokens":3000,"output_tokens":50}}
            """.ReplaceLineEndings(" "));
        Assert.Equal(3210, r.InputTokens);
        Assert.Equal(50, r.OutputTokens);
        Assert.Equal(200, r.CacheCreationTokens);
        Assert.Equal(3000, r.CacheReadTokens);
        Assert.Equal(0.0421m, r.CostUsd);
        Assert.Equal(7, r.Turns);
        Assert.Equal(12345L, r.ApiDurationMs);
    }

    [Fact]
    public void Result_without_the_fields_has_unknown_values_not_zero()
    {
        var r = ParseResultLine("""{"type":"result","is_error":false,"result":"ok","usage":{"input_tokens":10,"output_tokens":5}}""");
        Assert.Equal(10, r.InputTokens);
        Assert.Null(r.CacheCreationTokens);
        Assert.Null(r.CacheReadTokens);
        Assert.Null(r.CostUsd);
        Assert.Null(r.Turns);
        Assert.Null(r.ApiDurationMs);

        var bare = ParseResultLine("""{"type":"result","is_error":false}""");
        Assert.Null(bare.CacheReadTokens);
        Assert.Null(bare.CostUsd);
    }

    private static ClaudeResult Err(string? text) => new(true, text, 0, 0);

    [Fact]
    public void Rejected_event_with_error_result_is_limited_with_reset()
    {
        var (limited, resets) = ClaudeStreamParser.EvaluateLimit(Err("boom"), new ClaudeRateLimit("rejected", 1764158400));
        Assert.True(limited);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764158400), resets);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public void Reset_is_none_when_zero_or_missing(long? resetsAt)
    {
        var (limited, resets) = ClaudeStreamParser.EvaluateLimit(Err("x"), new ClaudeRateLimit("rejected", resetsAt));
        Assert.True(limited);
        Assert.Null(resets);
    }

    [Theory]
    [InlineData("Claude AI USAGE LIMIT reached")]
    [InlineData("You hit the Rate Limit")]
    [InlineData("5-hour Limit Reached")]
    public void Error_text_patterns_are_limits_even_with_allowed_event(string text)
    {
        Assert.True(ClaudeStreamParser.EvaluateLimit(Err(text), new ClaudeRateLimit("allowed", 5)).Limited);
        var (limited, resets) = ClaudeStreamParser.EvaluateLimit(Err(text), null);
        Assert.True(limited);
        Assert.Null(resets);
    }

    [Fact]
    public void Non_limit_cases_are_not_limited()
    {
        Assert.False(ClaudeStreamParser.EvaluateLimit(Err("some error"), new ClaudeRateLimit("allowed", 5)).Limited);
        Assert.False(ClaudeStreamParser.EvaluateLimit(Err(null), null).Limited);
        var ok = new ClaudeResult(false, null, 1, 1, "done");
        Assert.False(ClaudeStreamParser.EvaluateLimit(ok, new ClaudeRateLimit("rejected", 5)).Limited);
    }

    [Fact]
    public void Runner_maps_limit_into_agent_result()
    {
        var r = ClaudeAgentRunner.ToAgentResult(Err("usage limit"), new ClaudeRateLimit("rejected", 1764158400));
        Assert.False(r.Success);
        Assert.True(r.UsageLimited);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764158400), r.LimitResetsAt);
        var plain = ClaudeAgentRunner.ToAgentResult(Err("nope"), null);
        Assert.False(plain.UsageLimited);
        Assert.Null(plain.LimitResetsAt);
    }

    [Fact]
    public void Runner_carries_usage_into_agent_result()
    {
        var full = new ClaudeResult(false, null, 10, 5, "done", 3, 4, 0.5m, 6, 700);
        var usage = ClaudeAgentRunner.ToAgentResult(full, null).Usage;
        Assert.Equal(new ExecutionUsage(3, 4, 0.5m, 6, 700), usage);

        var none = ClaudeAgentRunner.ToAgentResult(new ClaudeResult(false, null, 10, 5, "done"), null).Usage;
        Assert.NotNull(none);
        Assert.Null(none!.CacheCreationTokens);
        Assert.Null(none.CacheReadTokens);
        Assert.Null(none.CostUsd);
        Assert.Null(none.Turns);
        Assert.Null(none.ApiDurationMs);
    }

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

    [Fact]
    public void A_long_tool_call_is_cut_to_the_cap()
    {
        var input = JsonSerializer.Serialize(new { file_path = "big.txt", content = new string('x', 10_000) });
        var line = $"{{\"type\":\"assistant\",\"message\":{{\"content\":[{{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Write\",\"input\":{input}}}]}}}}";

        var output = Assert.Single(ClaudeStreamParser.ParseLine(line).OfType<ClaudeOutput>()).Output;

        Assert.Equal("tool", output.Kind);
        Assert.True(output.Text.Length <= ClaudeArgs.MaxToolText + 20, $"length {output.Text.Length}");
        Assert.StartsWith("Write ", output.Text);
        Assert.EndsWith("… [truncated]", output.Text);
    }

    [Fact]
    public void A_short_tool_call_is_unchanged()
    {
        const string line = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Write\",\"input\":{\"file_path\":\"a.txt\",\"content\":\"ready\"}}]}}";

        var output = Assert.Single(ClaudeStreamParser.ParseLine(line).OfType<ClaudeOutput>()).Output;

        Assert.Equal("Write {\"file_path\":\"a.txt\",\"content\":\"ready\"}", output.Text);
    }

    [Theory]
    [InlineData("\"Path is outside allowed working directories\"")]
    [InlineData("[{\"type\":\"text\",\"text\":\"Path is outside allowed working directories\"}]")]
    public void A_failed_tool_result_becomes_an_error_line(string content)
    {
        var line = $"{{\"type\":\"user\",\"message\":{{\"role\":\"user\",\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_1\",\"is_error\":true,\"content\":{content}}}]}}}}";

        var output = Assert.Single(ClaudeStreamParser.ParseLine(line).OfType<ClaudeOutput>()).Output;

        Assert.Equal("error", output.Kind);
        Assert.Equal("Tool error: Path is outside allowed working directories", output.Text);
    }

    [Fact]
    public void A_long_tool_error_is_cut_to_the_cap()
    {
        var content = JsonSerializer.Serialize(new string('e', 10_000));
        var line = $"{{\"type\":\"user\",\"message\":{{\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_1\",\"is_error\":true,\"content\":{content}}}]}}}}";

        var output = Assert.Single(ClaudeStreamParser.ParseLine(line).OfType<ClaudeOutput>()).Output;

        Assert.StartsWith("Tool error: ", output.Text);
        Assert.True(output.Text.Length <= ClaudeArgs.MaxToolText + 20, $"length {output.Text.Length}");
        Assert.EndsWith("… [truncated]", output.Text);
    }

    [Fact]
    public void A_successful_tool_result_yields_nothing()
    {
        const string line = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"tool_use_id\":\"toolu_1\",\"type\":\"tool_result\",\"content\":\"File created successfully at: hello.txt\"}]}}";

        Assert.Empty(ClaudeStreamParser.ParseLine(line));
    }

    [Fact]
    public void A_successful_result_line_carries_its_result_text()
    {
        var result = Assert.IsType<ClaudeResult>(Assert.Single(
            ClaudeStreamParser.ParseLine("""{"type":"result","is_error":false,"result":"done"}""")));

        Assert.False(result.IsError);
        Assert.Equal("done", result.ResultText);
    }

    [Fact]
    public void A_failed_result_line_has_no_result_text()
    {
        var result = Assert.IsType<ClaudeResult>(Assert.Single(
            ClaudeStreamParser.ParseLine("""{"type":"result","is_error":true,"result":"boom"}""")));

        Assert.True(result.IsError);
        Assert.Equal("boom", result.ErrorText);
        Assert.Null(result.ResultText);
    }

    [Fact]
    public void The_read_tools_sample_parses()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Samples", "read-tools.jsonl"));
        var events = lines.SelectMany(ClaudeStreamParser.ParseLine).ToList();

        Assert.Contains(events.OfType<ClaudeOutput>(), e => e.Output.Kind == "tool" && e.Output.Text.StartsWith("Read "));
        var result = Assert.IsType<ClaudeResult>(events[^1]);
        Assert.False(result.IsError);
        Assert.False(string.IsNullOrWhiteSpace(result.ResultText));
    }

    [Fact]
    public void The_recorded_file_tools_sample_parses()
    {
        var events = ParseSample("file-tools.jsonl");

        Assert.Contains(events.OfType<ClaudeOutput>(), e => e.Output.Kind == "tool");
        Assert.Contains(events.OfType<ClaudeOutput>(), e => e.Output.Kind == "error" && e.Output.Text.StartsWith("Tool error: "));
        var result = Assert.Single(events.OfType<ClaudeResult>());
        Assert.False(result.IsError);
    }
}
