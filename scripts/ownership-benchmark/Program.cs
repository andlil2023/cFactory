using System.Diagnostics;
using System.Text.Json;
using CFactory.Core;
using CFactory.Workspaces;

// Compiled unchanged against each revision. Only recording is custom; Git, evaluation,
// selection, command execution and TRX inspection all use the revision being measured.
var (repo, fixture, scratch, name, sdk) = (args[0], args[1], args[2], args[3], args[4]);
var git = new GitWorkspaceProvider();
var ws = await git.CreateAsync(repo, fixture, Path.Combine(scratch, name), name, default);
var run = new Run(1, "benchmark", name, PbiSnapshot.Create(name), RunState.Running, null,
    DateTimeOffset.UtcNow, null, null, Repo: "fixture", RepoPath: repo, FinalVerificationEnrolled: true);
var context = new RunContext(run, ws.Path) { Workspace = ws };
var commands = new Commands();
var check = new TestImpactCheck(new VerifyCommand { Name = "solution-tests", Command = sdk,
    Args = ["test", "App.slnx", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"] }, git, commands);
var rows = new List<object>();
for (int task = 1; task <= 2; task++)
{
    if (task == 1 && Directory.EnumerateDirectories(ws.Path, "*", SearchOption.AllDirectories)
        .Any(d => Path.GetFileName(d) is "bin" or "obj")) throw new Exception("Fixture is not cold");
    context.TaskNumber = task;
    context.TaskTestEvidence.Clear();
    context.VerifyResults.Clear();
    commands.Calls.Clear();
    File.WriteAllText(Path.Combine(ws.Path, "Lib", "Product.cs"), $"namespace App; public class Product {{ public static int Value => {task}; }}\n");
    var services = new Output();
    var clock = Stopwatch.StartNew();
    var feedback = await check.CheckAsync(context, new(1, []), services, default);
    clock.Stop();
    if (feedback is not null) throw new Exception(feedback.Summary);
    var evidence = context.TaskTestEvidence.Single();
    var selection = services.Events["test-impact-evidence"];
    rows.Add(new { task, wallSeconds = clock.Elapsed.TotalSeconds,
        selectionSeconds = selection.GetProperty("selectionSeconds").GetDouble(),
        executionSeconds = selection.GetProperty("executionSeconds").GetDouble(),
        preparation = services.Events.TryGetValue("test-impact-ownership-preparation", out var prep) ? (JsonElement?)prep : null,
        calls = commands.Calls.ToArray(), evidence.Scope, evidence.FallbackReason,
        results = evidence.Results.Select(r => new { r.Method, outcome = r.Outcome.ToString() }).ToArray() });
    if (task == 1) await git.CommitAllAsync(ws, "First source edit", default);
}
Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

sealed class Commands : ICommandRunner
{
    private readonly ProcessCommandRunner real = new();
    public List<object> Calls { get; } = [];
    public async Task<CommandResult> RunAsync(CommandRequest req, Func<string, Task> line, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var result = await real.RunAsync(req, line, ct);
        Calls.Add(new { op = req.Args[0], target = Path.GetRelativePath(req.WorkingDirectory, Path.GetFullPath(req.Args[1], req.WorkingDirectory)).Replace('\\', '/'),
            filtered = req.Args.Contains("--filter"), seconds = timer.Elapsed.TotalSeconds, result.ExitCode, result.TimedOut });
        return result;
    }
}
sealed class Output : IAttemptServices
{
    public Dictionary<string, JsonElement> Events { get; } = [];
    public Task WriteAsync(string kind, string text)
    {
        if (kind is "test-impact-evidence" or "test-impact-ownership-preparation") Events.Add(kind, JsonSerializer.Deserialize<JsonElement>(text));
        return Task.CompletedTask;
    }
    public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt, IReadOnlyList<string> notes, CancellationToken ct) => throw new NotSupportedException();
}
