using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class GitHubPullRequestDispatchTests
{
    private const string Branch = "cfactory/run-83";
    private const string PullRequestUrl = "https://github.com/acme/widgets/pull/42";

    [Fact]
    public async Task Reopened_issue_run_dispatches_the_same_closing_reference_after_a_create_failure()
    {
        var directory = Directory.CreateTempSubdirectory("cfactory-pr-dispatch-");
        var dbPath = Path.Combine(directory.FullName, "factory.db");
        try
        {
            long runId;
            await using (var seed = new SqliteRunStore(dbPath, TimeProvider.System))
            {
                await seed.InitializeAsync();
                var run = await seed.AddRunAsync("https://github.com/acme/widgets/issues/7", "Fix login",
                    PbiSnapshot.Create("Snapshot mentions #17"), "widgets", directory.FullName,
                    hostingProvider: GitHosting.GitHub, githubRepository: "acme/widgets");
                runId = run.Id;
                await seed.SetRunWorkspaceAsync(runId, Branch, Path.Combine(directory.FullName, "workspace"));
                await seed.SetRunStateAsync(runId, RunState.Running);
                await seed.SetRunStateAsync(runId, RunState.Succeeded);
            }

            await using var reopened = new SqliteRunStore(dbPath, TimeProvider.System);
            await reopened.InitializeAsync();
            var config = new FactoryConfig
            {
                Repos = new()
                {
                    ["widgets"] = new()
                    {
                        Path = directory.FullName, BaseBranch = "develop",
                        HostingProvider = GitHosting.GitHub, GitHubRepository = "acme/widgets",
                    },
                },
            };
            var commands = new RecordingGitHubRunner();
            var service = new PullRequestService(reopened, commands, config);
            static Task<string> Describe() => Task.FromResult("## Evidence\nValidated\nWARNING: verify compatibility\nFixes #31");

            await Assert.ThrowsAsync<PullRequestFailedException>(() => service.OpenAsync(runId, Describe));
            var failed = (await reopened.GetRunAsync(runId))!;
            Assert.Null(failed.PullRequestId);
            Assert.Null(failed.PullRequestUrl);
            Assert.False(File.Exists(Assert.Single(commands.Creates).Path));

            await service.OpenAsync(runId, Describe);

            var saved = (await reopened.GetRunAsync(runId))!;
            Assert.Equal((42L, PullRequestUrl), (saved.PullRequestId, saved.PullRequestUrl));
            Assert.Equal(2, commands.Creates.Count);
            Assert.All(commands.Creates, create =>
            {
                Assert.Equal("## Evidence\nValidated\nWARNING: verify compatibility\nRefs #31\n\nCloses #7\n", create.Body);
                Assert.False(File.Exists(create.Path));
            });
        }
        finally
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(connection);
            directory.Delete(recursive: true);
        }
    }

    private sealed class RecordingGitHubRunner : ICommandRunner
    {
        public List<(string Path, string Body)> Creates { get; } = [];

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            switch ($"{request.FileName} {string.Join(' ', request.Args)}")
            {
                case "git remote get-url --push --all origin":
                    await onLine("https://github.com/acme/widgets.git");
                    break;
                case "gh auth status --hostname github.com":
                case "git push origin " + Branch:
                    break;
                default:
                    Assert.Equal("gh", request.FileName);
                    Assert.Equal(["pr", "create", "--draft", "--repo", "github.com/acme/widgets", "--head", Branch,
                        "--base", "develop", "--title", "Fix login", "--body-file"], request.Args.SkipLast(1).ToArray());
                    var path = request.Args.Last();
                    Creates.Add((path, await File.ReadAllTextAsync(path, ct)));
                    if (Creates.Count == 1) return new CommandResult(1, false, TimeSpan.Zero);
                    await onLine(PullRequestUrl);
                    break;
            }
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }
}
