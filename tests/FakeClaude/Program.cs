using System.Diagnostics;
using System.Text;
using System.Text.Json;

// Stand-in for `claude -p --output-format stream-json`. The mode is chosen by an argument (the tests pass it as
// the request's model, which the runner puts after --model):
//   echo-stdin  read stdin, emit it as one assistant text line, then a success result
//   flood-first write about 200 KB to stdout BEFORE reading stdin, then echo the stdin length as the result text
//   emit-no-read emit a text line, then sleep 60 s without ever reading stdin (a large prompt write blocks)
//   print-env   emit the names (and values) of ANTHROPIC_* and CFACTORY_TEST_* variables, then a success result
//   print-args  emit the received arguments as one assistant text line, then a success result
//   fail        write to stderr, exit 1, emit nothing on stdout
//   hang        spawn a child copy of itself (mode "sleep"), emit "pids <self> <child>", then sleep 60 s
//   sleep       sleep 60 s (bounded so a failed test cannot leave orphans forever)
var utf8 = new UTF8Encoding(false);
var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };

void Emit(object value) => stdout.WriteLine(JsonSerializer.Serialize(value));
void EmitText(string text) => Emit(new
{
    type = "assistant",
    message = new { content = new object[] { new { type = "text", text } } },
});
void EmitSuccess() => Emit(new
{
    type = "result",
    subtype = "success",
    is_error = false,
    result = "ok",
    usage = new { input_tokens = 3, cache_creation_input_tokens = 0, cache_read_input_tokens = 0, output_tokens = 5 },
});

if (args.Contains("echo-stdin"))
{
    using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
    EmitText(stdin.ReadToEnd());
    EmitSuccess();
    return 0;
}

if (args.Contains("flood-first"))
{
    // More than any pipe buffer: a parent that writes stdin before reading stdout deadlocks here.
    var filler = new string('x', 1000);
    for (var i = 0; i < 200; i++) EmitText(filler);
    using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
    EmitText($"stdin-length {stdin.ReadToEnd().Length}");
    EmitSuccess();
    return 0;
}

if (args.Contains("emit-no-read"))
{
    EmitText("started");
    Thread.Sleep(TimeSpan.FromSeconds(60));
    return 0;
}

if (args.Contains("print-env"))
{
    var lines = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .Select(e => $"{e.Key}={e.Value}")
        .Where(l => l.StartsWith("ANTHROPIC_") || l.StartsWith("CFACTORY_TEST_"))
        .OrderBy(l => l, StringComparer.Ordinal);
    EmitText("env:" + string.Join(";", lines));
    EmitSuccess();
    return 0;
}

if (args.Contains("print-args"))
{
    EmitText(string.Join(" ", args));
    EmitSuccess();
    return 0;
}

if (args.Contains("fail"))
{
    Console.Error.WriteLine("fake claude exploded");
    return 1;
}

if (args.Contains("hang"))
{
    var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "sleep") { UseShellExecute = false })!;
    EmitText($"pids {Environment.ProcessId} {child.Id}");
    Thread.Sleep(TimeSpan.FromSeconds(60));
    return 0;
}

if (args.Contains("sleep"))
{
    Thread.Sleep(TimeSpan.FromSeconds(60));
    return 0;
}

Console.Error.WriteLine("FakeClaude: no known mode in arguments");
return 2;
