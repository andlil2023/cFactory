using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class ArtifactSealServiceTests
{
    private static readonly string Fingerprint = new('b', 64);
    private static readonly string InputHash = new('c', 64);
    private static readonly TimeSpan BoundaryTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task PublishesEveryRawPayloadIncludingProtectedBaselineAndReopensMatchingDigest()
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await ReserveAsync(store, mode: "baseline");
        byte[] bomAndCrlf = [0xef, 0xbb, 0xbf, .. "a\r\n"u8];
        byte[] lf = "é\n"u8.ToArray();
        tree.Write("out/generated.txt", bomAndCrlf);
        tree.Write("out/baseline.txt", lf);
        Assert.Equal(ArtifactPathDecision.Match, TempTree.Policy.EvaluateProtection("out/baseline.txt"));
        Assert.Equal(ArtifactPathDecision.Match, TempTree.Policy.EvaluateBaseline("app", "out/baseline.txt"));

        Assert.True(await tree.SealAsync(new(store, store), id));

        string candidate = Assert.Single(Directory.GetFileSystemEntries(tree.Private));
        var digest = AssertCandidate(candidate, new() { ["out/generated.txt"] = bomAndCrlf, ["out/baseline.txt"] = lf });
        await using var reopened = tree.OpenStore();
        var row = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(id, row.GenerationId);
        Assert.Equal(TempTree.Policy.Revision, row.PolicyRevision);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal(new GenerationHistoryResult(GenerationOutcome.Sealed, "Generation sealed.", Fingerprint,
            InputHash, GenerationMethodEvidence.Completed, digest), row.Result);
        Assert.False(await tree.SealAsync(new(reopened, reopened), id));
        Assert.Equal(candidate, Assert.Single(Directory.GetFileSystemEntries(tree.Private)));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("policy")]
    [InlineData("utf8")]
    [InlineData("bytes")]
    public async Task RejectsIncompleteSetsWithoutPublishingOrRetainingScratch(string rejection)
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await ReserveAsync(store);
        if (rejection != "empty") tree.Write("out/a.txt", "abcdef"u8.ToArray());
        if (rejection == "policy") tree.Write("out/z.bin", "text"u8.ToArray());
        if (rejection == "utf8") tree.Write("out/z.txt", [0xc3, 0x28]);
        if (rejection == "bytes") tree.Write("out/z.txt", "12345"u8.ToArray());
        Task<bool> Seal() => tree.SealAsync(new(store, store), id);

        switch (rejection)
        {
            case "empty": Assert.False(await Seal()); break;
            case "policy": await Assert.ThrowsAsync<IOException>(Seal); break;
            case "utf8": await Assert.ThrowsAsync<DecoderFallbackException>(Seal); break;
            case "bytes": await Assert.ThrowsAsync<InvalidDataException>(Seal); break;
        }

        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        await using var reopened = tree.OpenStore();
        var row = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(id, row.GenerationId);
        Assert.Null(row.FinishedAt);
        Assert.Null(row.Result);
    }

    [Fact]
    public Task TerminalLoserDiscardsCandidateAndCanReuseRejectedAllowance() => VerifyTerminalLossAsync(withRedirect: false);

    [Fact]
    public Task TerminalLoserDoesNotFollowRedirectInOwnedCleanupScope() => VerifyTerminalLossAsync(withRedirect: true);

    private static async Task VerifyTerminalLossAsync(bool withRedirect)
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        await using var competitor = tree.OpenStore();
        const string output = "out/value.txt";
        byte[] earlierBytes = "prior"u8.ToArray();
        byte[] rejectedBytes = "0123456789"u8.ToArray();
        // Prior sealed usage in the same run is deliberately denied at this task's
        // conservative gate. Another run's actual sealed candidate shares the private root.
        string earlier = await ReserveAsync(store, run: 2);
        tree.Write(output, earlierBytes);
        Assert.True(await tree.SealAsync(new(store, store), earlier, run: 2));
        string priorCandidate = Assert.Single(Directory.GetDirectories(tree.Private));
        string priorDigest = AssertCandidate(priorCandidate, new() { [output] = earlierBytes });
        var before = Assert.Single(await store.GetGenerationHistoryAsync(2));
        Assert.Equal(priorDigest, before.Result?.ManifestHash);

        string outside = Directory.CreateDirectory(Path.Combine(tree.Root, "outside")).FullName;
        string sentinel = Path.Combine(outside, "sentinel");
        File.WriteAllText(sentinel, "outside");
        string id = await ReserveAsync(store);
        string? losingCandidate = null;
        string? redirect = null;
        var boundary = new CompletionBoundary(store, async attempted =>
        {
            losingCandidate = Assert.Single(Directory.GetDirectories(tree.Private), path => path != priorCandidate);
            Assert.Equal(attempted.ManifestHash, AssertCandidate(losingCandidate, new() { [output] = rejectedBytes }));
            if (withRedirect)
            {
                // Replace a tracked file so cleanup must reject a redirect at a name it normally deletes.
                redirect = Path.Combine(losingCandidate, "00000000");
                File.Delete(redirect);
                RedirectTestSupport.CreateDirectoryRedirect(redirect, outside, junction: true);
                Assert.Equal("outside", File.ReadAllText(Path.Combine(redirect, "sentinel")));
            }
            Assert.True(await competitor.CompleteGenerationAsync(new(id, GenerationOutcome.Canceled,
                GenerationDiagnostic.Canceled, InputHash, Fingerprint, GenerationMethodEvidence.Invoked, null)));
            return await store.CompleteGenerationAsync(attempted);
        });
        tree.Write(output, rejectedBytes);

        Assert.False(await tree.SealAsync(new(boundary, store), id));
        Assert.NotNull(losingCandidate);
        if (withRedirect)
        {
            Assert.Equal(redirect, Assert.Single(Directory.GetFileSystemEntries(losingCandidate)));
            Assert.True((File.GetAttributes(redirect!) & FileAttributes.ReparsePoint) != 0);
            Directory.Delete(redirect!);
            Directory.Delete(losingCandidate);
        }
        Assert.Equal(priorCandidate, Assert.Single(Directory.GetFileSystemEntries(tree.Private)));
        Assert.Equal("outside", File.ReadAllText(sentinel));
        Assert.Equal(priorDigest, AssertCandidate(priorCandidate, new() { [output] = earlierBytes }));

        await using var reopened = tree.OpenStore();
        var winner = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(id, winner.GenerationId);
        Assert.NotNull(winner.FinishedAt);
        Assert.Equal(new GenerationHistoryResult(GenerationOutcome.Canceled, "Generation canceled.", InputHash,
            Fingerprint, GenerationMethodEvidence.Invoked, null), winner.Result);
        Assert.Equal(before, Assert.Single(await reopened.GetGenerationHistoryAsync(2)));

        string next = await ReserveAsync(reopened, secondExecution: true);
        Assert.True(await tree.SealAsync(new(reopened, reopened), next)); // Exactly the whole 10-byte allowance.
        var history = await reopened.GetGenerationHistoryAsync(1);
        Assert.Equal(winner, history[0]);
        Assert.Equal(next, history[1].GenerationId);
        string nextCandidate = Assert.Single(Directory.GetDirectories(tree.Private), path => path != priorCandidate);
        Assert.Equal(history[1].Result?.ManifestHash, AssertCandidate(nextCandidate, new() { [output] = rejectedBytes }));
        Assert.Equal(GenerationOutcome.Sealed, history[1].Result?.Outcome);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReconcilesCandidateAgainstDurableHistoryWhenCompletionDoesNotReportSuccess(bool commit, bool throws)
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await ReserveAsync(store);
        byte[] bytes = "text"u8.ToArray();
        tree.Write("out/value.txt", bytes);
        await using var winnerStore = tree.OpenStore();
        var failure = new IOException("Completion observation failed.");
        var boundary = new CompletionBoundary(store, async completion =>
        {
            if (commit) Assert.True(await winnerStore.CompleteGenerationAsync(completion));
            if (throws) throw failure;
            return await store.CompleteGenerationAsync(completion);
        });

        Task<bool> Seal() => tree.SealAsync(new(boundary, store), id);
        if (throws) Assert.Same(failure, await Assert.ThrowsAsync<IOException>(Seal));
        else Assert.False(await Seal());

        await using var reopened = tree.OpenStore();
        var row = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        if (commit)
        {
            Assert.Equal(GenerationOutcome.Sealed, row.Result?.Outcome);
            string candidate = Assert.Single(Directory.GetFileSystemEntries(tree.Private));
            Assert.Equal(row.Result?.ManifestHash, AssertCandidate(candidate, new() { ["out/value.txt"] = bytes }));
        }
        else
        {
            Assert.Null(row.Result);
            Assert.Null(row.FinishedAt);
            Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        }
    }

    [Fact]
    public async Task DistinctReservationsInSameRunCannotCollectAgainstTheSameAllowance()
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        await using var competitor = tree.OpenStore();
        string first = await ReserveAsync(store);
        string second = await ReserveAsync(competitor, secondExecution: true);
        tree.Write("out/value.txt", "123456"u8.ToArray());
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new CompletionBoundary(store, async completion =>
        {
            prepared.SetResult();
            await release.Task.WaitAsync(BoundaryTimeout);
            return await store.CompleteGenerationAsync(completion);
        });
        var observed = new CompletionBoundary(competitor, competitor.CompleteGenerationAsync, () => secondRead.TrySetResult());
        Task<bool> firstSeal = tree.SealAsync(new(paused, store), first);
        Task<bool>? secondSeal = null;
        bool readDuringCollection;
        int candidatesDuringCollection;
        try
        {
            await prepared.Task.WaitAsync(BoundaryTimeout);
            secondSeal = tree.SealAsync(new(observed, competitor), second);
            // While the first candidate is prepared but not committed, the second must
            // not even start the history read that establishes its available allowance.
            readDuringCollection = await Task.WhenAny(secondRead.Task, Task.Delay(250)) == secondRead.Task;
            candidatesDuringCollection = Directory.GetDirectories(tree.Private).Length;
        }
        finally { release.TrySetResult(); }

        bool won = await firstSeal.WaitAsync(BoundaryTimeout);
        bool competitorWon = await secondSeal.WaitAsync(BoundaryTimeout);
        Assert.False(readDuringCollection);
        Assert.Equal(1, candidatesDuringCollection);
        Assert.True(won);
        Assert.False(competitorWon);
        Assert.True(secondRead.Task.IsCompletedSuccessfully);
        var history = await competitor.GetGenerationHistoryAsync(1);
        Assert.Equal(GenerationOutcome.Sealed, history[0].Result?.Outcome);
        Assert.Null(history[1].Result);
        Assert.Single(Directory.GetDirectories(tree.Private));
    }

    private static string AssertCandidate(string candidate, Dictionary<string, byte[]> expected)
    {
        byte[] manifest = File.ReadAllBytes(Path.Combine(candidate, "manifest.json"));
        using var json = JsonDocument.Parse(manifest);
        Assert.Equal(1, json.RootElement.GetProperty("Version").GetInt32());
        Assert.Equal(Path.GetFileName(candidate), json.RootElement.GetProperty("CandidateId").GetString());
        var entries = json.RootElement.GetProperty("Entries").EnumerateArray().ToArray();
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),
            entries.Select(entry => entry.GetProperty("Name").GetString()).Order(StringComparer.Ordinal));
        var payloads = new HashSet<string>(StringComparer.Ordinal) { "manifest.json" };
        foreach (var entry in entries)
        {
            var bytes = expected[entry.GetProperty("Name").GetString()!];
            string payload = entry.GetProperty("Payload").GetString()!;
            Assert.Matches("^[0-9]{8}$", payload);
            Assert.True(payloads.Add(payload));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(candidate, payload)));
            Assert.Equal(bytes.LongLength, entry.GetProperty("Size").GetInt64());
            Assert.Equal(Digest(bytes), entry.GetProperty("Sha256").GetString());
        }
        Assert.Equal(payloads.Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(candidate).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        return Digest(manifest);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task<string> ReserveAsync(SqliteRunStore store, long run = 1, bool secondExecution = false, string mode = "current")
    {
        int number = secondExecution ? 2 : 1;
        long execution = secondExecution ? 3 : run;
        var reservation = await store.ReserveGenerationAsync(new(run, number, number, execution,
            TempTree.Policy.Revision, "app", "Example.Tests.Method", mode, new string('a', 40)));
        Assert.NotNull(reservation.GenerationId);
        return reservation.GenerationId;
    }

    private sealed class CompletionBoundary(SqliteRunStore inner, Func<GenerationCompletion, Task<bool>> complete,
        Action? onRead = null) : IGenerationResultStore
    {
        public Task<bool> CompleteGenerationAsync(GenerationCompletion completion) => complete(completion);
        public Task<IReadOnlyList<GenerationHistoryRecord>> GetGenerationHistoryAsync(long runId)
        {
            onRead?.Invoke();
            return inner.GetGenerationHistoryAsync(runId);
        }
    }

    private sealed class TempTree : IDisposable
    {
        internal static readonly ArtifactPolicySnapshot Policy = ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig
        {
            Enabled = true, MaxFileBytes = 10, MaxGenerationBytes = 10, MaxRunBytes = 10,
            Projects = new() { ["app"] = new() { Project = "App.csproj", BaselineInputs = ["out/baseline.txt"] } },
            AllowedDestinations = ["out/*.txt"], ProtectedPaths = ["out/baseline.txt"], AllowedExtensions = [".txt"]
        });
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "seal-" + Guid.NewGuid().ToString("N"));
        internal string Private { get; }
        private string Source { get; }
        private ArtifactStorageBoundaries Boundaries { get; }
        private string Database => Path.Combine(Root, "runs.db");

        internal TempTree()
        {
            string copy = Make("source-copy");
            Source = Directory.CreateDirectory(Path.Combine(copy, "output")).FullName;
            Private = Make("private");
            string git = Make("git");
            Boundaries = new(git, Make("worktree"), copy, git);
        }

        private string Make(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
        internal SqliteRunStore OpenStore() => new(Database, TimeProvider.System);

        internal async Task InitializeAsync(SqliteRunStore store)
        {
            await store.InitializeAsync();
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at)
                VALUES (1,'text','run','body','hash','Running','2026'),(2,'text','run','body','hash','Running','2026');
                INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task)
                VALUES (1,1,'implement','implement','model','Running','2026',1,1),
                       (2,2,'implement','implement','model','Running','2026',1,1),
                       (3,1,'implement','implement','model','Running','2026',2,2);
                """;
            await cmd.ExecuteNonQueryAsync();
            await store.CaptureArtifactPolicyAsync(1, Policy);
            await store.CaptureArtifactPolicyAsync(2, Policy);
        }

        internal void Write(string name, byte[] bytes)
        {
            string path = Path.Combine(Source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        internal Task<bool> SealAsync(ArtifactSealService service, string id, long run = 1) =>
            service.SealAsync(run, id, Source, Private, Boundaries, Fingerprint, InputHash, GenerationMethodEvidence.Completed);

        public void Dispose()
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
            SqliteConnection.ClearPool(conn);
            RedirectTestSupport.DeleteTree(Root);
        }
    }
}
