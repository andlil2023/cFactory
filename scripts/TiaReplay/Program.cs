using System.Diagnostics;
using CFactory.Core;
using CFactory.Workspaces;

// Run only on a trusted disposable worktree containing the uncommitted task patch.
// Same factory process runner, workspace guards, SDK flags, and evidence checks as task verification.
if (args.Length != 6 || args[0] is not ("full" or "selected"))
    throw new ArgumentException("full|selected REPO WORKTREE BASE BRANCH TEST_PROJECT");
var provider = new GitWorkspaceProvider();
var ws = await provider.OpenAsync(args[1], args[3], args[2], args[4], default);
var context = new RunContext(new Run(1, "replay", "replay", PbiSnapshot.Create("replay"), RunState.Running, null,
    DateTimeOffset.UtcNow, null, null, Repo: "replay", RepoPath: ws.RepoPath, FinalVerificationEnrolled: true), ws.Path)
    { Workspace = ws, TaskNumber = 1 };
var cmd = new VerifyCommand { Name = "tests", Command = "dotnet", Args = ["test", args[5], "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"] };
var runner = new ProcessCommandRunner();
IAttemptCheck check = args[0] == "selected" ? new TestImpactCheck(cmd, provider, runner) : new VerifyCommandCheck(cmd, runner);
var timer = Stopwatch.StartNew();
var failure = await check.CheckAsync(context, new(1, []), new Output(), default);
Console.WriteLine($"{args[0]} wall: {timer.Elapsed.TotalSeconds:F2}s. {failure?.Summary ?? "Passed"}");
return failure is null ? 0 : 1;

sealed class Output : IAttemptServices
{
    public Task WriteAsync(string kind, string text) { Console.WriteLine($"{kind}: {text}"); return Task.CompletedTask; }
    public Task<CheckAgentRun> RunAgentAsync(string stage, string role, ToolProfile tools, string prompt, IReadOnlyList<string> notes, CancellationToken ct) =>
        throw new InvalidOperationException("Verification unexpectedly dispatched an agent.");
}
