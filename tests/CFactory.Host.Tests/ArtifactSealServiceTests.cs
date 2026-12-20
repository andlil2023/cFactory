using System.Runtime.InteropServices;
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
        string id = await tree.ReserveAsync(store, mode: "baseline");
        byte[] bomAndCrlf = [0xef, 0xbb, 0xbf, .. "a\r\n"u8];
        byte[] lf = "é\n"u8.ToArray();
        tree.Write("out/generated.txt", bomAndCrlf);
        tree.Write("out/baseline.txt", lf);
        Assert.Equal(ArtifactPathDecision.Match, tree.Policy.EvaluateProtection("out/baseline.txt"));
        Assert.Equal(ArtifactPathDecision.Match, tree.Policy.EvaluateBaseline("app", "out/baseline.txt"));

        Assert.True(await tree.SealAsync(new(store, store), id));

        string candidate = Assert.Single(Directory.GetFileSystemEntries(tree.Private));
        var digest = AssertCandidate(candidate, new() { ["out/generated.txt"] = bomAndCrlf, ["out/baseline.txt"] = lf });
        await using var reopened = tree.OpenStore();
        var row = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(id, row.GenerationId);
        Assert.Equal(tree.Policy.Revision, row.PolicyRevision);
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
        string id = await tree.ReserveAsync(store);
        if (rejection != "empty") tree.Write("out/a.txt", "abcdef"u8.ToArray());
        if (rejection == "policy") tree.Write("out/z.bin", "text"u8.ToArray());
        if (rejection == "utf8") tree.Write("out/z.txt", [0xc3, 0x28]);
        if (rejection == "bytes") tree.Write("out/z.txt", "12345"u8.ToArray());
        byte[]? prefix = null;
        Task<bool> Seal() => tree.SealAsync(new(store, store, path =>
            prefix = File.ReadAllBytes(Path.Combine(path, "00000000"))), id);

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
        if (rejection == "empty") return;
        Assert.Equal("abcdef"u8.ToArray(), prefix);
        File.Delete(Path.Combine(tree.Source, "out", rejection == "policy" ? "z.bin" : "z.txt"));
        tree.Write("out/a.txt", "0123456789"u8.ToArray());
        Assert.True(await tree.SealAsync(new(reopened, reopened), id));
        var retry = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(retry.Result?.ManifestHash, AssertCandidate(Assert.Single(Directory.GetDirectories(tree.Private)),
            new() { ["out/a.txt"] = "0123456789"u8.ToArray() }));
    }

    [Fact]
    public async Task ExtendedStoragePreservesSupplementaryNamesAndRejectsLossyUnicode()
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await tree.ReserveAsync(store);
        const string invalid = "out/\ud800.txt";
        tree.Write(invalid, [65]);
        tree.Write("out/\ufffd.txt", [66]);
        await Assert.ThrowsAsync<EncoderFallbackException>(() => tree.SealAsync(new(store, store), id));
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        Assert.Null(Assert.Single(await store.GetGenerationHistoryAsync(1)).Result);
        File.Delete(Path.Combine(tree.Source, invalid));
        tree.Write("out/\U0001F331.txt", [67]);
        Assert.True(await tree.SealAsync(new(store, store), id, extended: true));
        AssertCandidate(Assert.Single(Directory.GetDirectories(tree.Private)),
            new() { ["out/\ufffd.txt"] = [66], ["out/\U0001F331.txt"] = [67] });
    }

    [Fact]
    public async Task ReferenceFlushFailurePreventsCompletion()
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await tree.ReserveAsync(store);
        tree.Write("out/a.txt", [65]);
        var boundary = new CompletionBoundary(store, _ => throw new InvalidOperationException("Premature completion"));
        var failure = new IOException("Flush failed");
        var service = new ArtifactSealService(boundary, store, beforeReferenceFlush: () => throw failure);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => tree.SealAsync(service, id)));
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        Assert.Null(Assert.Single(await store.GetGenerationHistoryAsync(1)).Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewServiceReconcilesUncertainPublicationFromPrivateReceipt(bool commit)
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await tree.ReserveAsync(store);
        tree.Write("out/a.txt", [65]);
        var failure = new IOException("Completion interrupted");
        bool unavailable = false;
        var boundary = new CompletionBoundary(store, async completion =>
        {
            if (commit) Assert.True(await store.CompleteGenerationAsync(completion));
            unavailable = true;
            throw failure;
        }, () => { if (unavailable) throw new IOException("History temporarily unavailable"); });
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => tree.SealAsync(new(boundary, store), id)));
        string prepared = Assert.Single(Directory.GetDirectories(tree.Private));
        string digest = AssertCandidate(prepared, new() { ["out/a.txt"] = [65] });
        Assert.Single(Directory.GetFiles(tree.Private));
        await using var reopened = tree.OpenStore();
        var prior = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(commit ? digest : null, prior.Result?.ManifestHash);
        File.Delete(Path.Combine(tree.Source, "out/a.txt"));
        Assert.False(await tree.SealAsync(new(reopened, reopened), id));
        Assert.Empty(Directory.GetFiles(tree.Private));
        Assert.Equal(prior, Assert.Single(await reopened.GetGenerationHistoryAsync(1)));
        if (commit) Assert.Equal(digest, AssertCandidate(Assert.Single(Directory.GetDirectories(tree.Private)), new() { ["out/a.txt"] = [65] }));
        else Assert.Empty(Directory.GetDirectories(tree.Private));
    }

    [Fact]
    public async Task TerminalLossRemainsFalseAndCleanupRetriesAfterReaderCloses()
    {
        using var tree = new TempTree();
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        string id = await tree.ReserveAsync(store);
        tree.Write("out/a.txt", [65]);
        FileStream? held = null;
        var boundary = new CompletionBoundary(store, async attempted =>
        {
            held = File.Open(Path.Combine(tree.Private, attempted.ManifestHash!, "00000000"), FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.True(await store.CompleteGenerationAsync(new(id, GenerationOutcome.Canceled,
                GenerationDiagnostic.Canceled, InputHash, Fingerprint, GenerationMethodEvidence.Invoked, null)));
            return await store.CompleteGenerationAsync(attempted);
        });
        try
        {
            Assert.False(await tree.SealAsync(new(boundary, store), id));
            Assert.Equal(65, held!.ReadByte());
            Assert.Single(Directory.GetFiles(tree.Private));
        }
        finally { held?.Dispose(); }
        await using var reopened = tree.OpenStore();
        var winner = Assert.Single(await reopened.GetGenerationHistoryAsync(1));
        Assert.Equal(GenerationOutcome.Canceled, winner.Result?.Outcome);
        Assert.False(await tree.SealAsync(new(reopened, reopened), id));
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        Assert.Equal(winner, Assert.Single(await reopened.GetGenerationHistoryAsync(1)));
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
        // Another run's actual sealed candidate shares the private root but not the budget.
        string earlier = await tree.ReserveAsync(store, run: 2);
        tree.Write(output, earlierBytes);
        Assert.True(await tree.SealAsync(new(store, store), earlier, run: 2));
        string priorCandidate = Assert.Single(Directory.GetDirectories(tree.Private));
        string priorDigest = AssertCandidate(priorCandidate, new() { [output] = earlierBytes });
        var before = Assert.Single(await store.GetGenerationHistoryAsync(2));
        Assert.Equal(priorDigest, before.Result?.ManifestHash);

        string outside = Directory.CreateDirectory(Path.Combine(tree.Root, "outside")).FullName;
        string sentinel = Path.Combine(outside, "sentinel");
        File.WriteAllText(sentinel, "outside");
        string id = await tree.ReserveAsync(store);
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

        string next = await tree.ReserveAsync(reopened, secondExecution: true);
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
        string id = await tree.ReserveAsync(store);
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
    public async Task DistinctReservationsInSameRunCannotSpendCapacityHeldByASealedSet()
    {
        using var tree = new TempTree(maxGenerationBytes: 6);
        await using var store = tree.OpenStore();
        await tree.InitializeAsync(store);
        await using var competitor = tree.OpenStore();
        string first = await tree.ReserveAsync(store);
        string second = await tree.ReserveAsync(competitor, secondExecution: true);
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
        byte[]? rejectedScratch = null;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondService = new ArtifactSealService(observed, competitor, rejectedScratchObserver: path =>
            rejectedScratch = File.ReadAllBytes(Assert.Single(Directory.GetFileSystemEntries(path))),
            waitingForRun: () => queued.TrySetResult());
        Task<bool> firstSeal = tree.SealAsync(new(paused, store), first);
        Task<bool>? secondSeal = null;
        bool readDuringCollection;
        int candidatesDuringCollection;
        try
        {
            await prepared.Task.WaitAsync(BoundaryTimeout);
            tree.Write("out/value.txt", "abcde"u8.ToArray()); // Fits alone, exceeds the post-winner remainder by one.
            secondSeal = tree.SealAsync(secondService, second);
            // While the first candidate is prepared but not committed, the second must
            // not even start the history read that establishes its available allowance.
            await queued.Task.WaitAsync(BoundaryTimeout);
            readDuringCollection = secondRead.Task.IsCompleted;
            candidatesDuringCollection = Directory.GetDirectories(tree.Private).Length;
        }
        finally { release.TrySetResult(); }

        Assert.True(await firstSeal.WaitAsync(BoundaryTimeout));
        await Assert.ThrowsAsync<InvalidDataException>(() => secondSeal!.WaitAsync(BoundaryTimeout));
        Assert.False(readDuringCollection);
        Assert.Equal(1, candidatesDuringCollection);
        Assert.True(secondRead.Task.IsCompletedSuccessfully);
        Assert.Equal("abcd"u8.ToArray(), rejectedScratch); // Observed before the losing candidate was discarded.

        await using var reopened = tree.OpenStore();
        var history = await reopened.GetGenerationHistoryAsync(1);
        var winner = Assert.Single(history, row => row.Result?.Outcome == GenerationOutcome.Sealed);
        Assert.Equal(first, winner.GenerationId);
        var unfinished = Assert.Single(history, row => row.GenerationId == second);
        Assert.Null(unfinished.Result);
        Assert.Null(unfinished.FinishedAt);
        string firstCandidate = Assert.Single(Directory.GetDirectories(tree.Private));
        Assert.Equal(winner.Result!.ManifestHash, AssertCandidate(firstCandidate,
            new() { ["out/value.txt"] = "123456"u8.ToArray() }));

        // The rejected five bytes must not charge the run. The four-byte retry
        // takes cumulative usage to ten, above the six-byte generation ceiling.
        // Unrelated, unreadable private scratch must not affect that calculation.
        string unrelated = Directory.CreateDirectory(Path.Combine(tree.Private, Digest(Guid.NewGuid().ToByteArray()))).FullName;
        string unrelatedManifest = Path.Combine(unrelated, "manifest.json");
        File.WriteAllText(unrelatedManifest, "unpublished");
        tree.Write("out/value.txt", "1234"u8.ToArray());
        using (File.Open(unrelatedManifest, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.True(await tree.SealAsync(new(reopened, reopened), second));
        Assert.Equal("unpublished", File.ReadAllText(unrelatedManifest));

        // A third reservation cannot spend either prior winner's bytes again.
        await using var finalStore = tree.OpenStore();
        string third = await tree.ReserveAsync(finalStore, thirdExecution: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => tree.SealAsync(new(finalStore, finalStore), third));
        var finalHistory = await finalStore.GetGenerationHistoryAsync(1);
        Assert.Equal(winner, Assert.Single(finalHistory, row => row.GenerationId == first));
        var secondWinner = Assert.Single(finalHistory, row => row.GenerationId == second);
        Assert.Equal(GenerationOutcome.Sealed, secondWinner.Result?.Outcome);
        Assert.Null(Assert.Single(finalHistory, row => row.GenerationId == third).Result);
        string secondCandidate = Assert.Single(Directory.GetDirectories(tree.Private), path => path != firstCandidate && path != unrelated);
        Assert.Equal(winner.Result.ManifestHash, AssertCandidate(firstCandidate,
            new() { ["out/value.txt"] = "123456"u8.ToArray() }));
        Assert.Equal(secondWinner.Result?.ManifestHash, AssertCandidate(secondCandidate,
            new() { ["out/value.txt"] = "1234"u8.ToArray() }));
    }

    [Theory]
    [InlineData("missing manifest")]
    [InlineData("manifest digest mismatch")]
    [InlineData("missing payload")]
    [InlineData("changed payload")]
    [InlineData("extra payload")]
    [InlineData("redirected candidate")]
    [InlineData("linked payload")]
    public async Task ReopenedRunRejectsUnprovablePriorUsageBeforeCollection(string damage)
    {
        using var tree = new TempTree();
        string next;
        GenerationHistoryRecord winner;
        const string output = "out/value.txt";
        byte[] earlierBytes = "abcdef"u8.ToArray();
        await using (var store = tree.OpenStore())
        {
            await tree.InitializeAsync(store);
            string first = await tree.ReserveAsync(store);
            tree.Write(output, earlierBytes);
            Assert.True(await tree.SealAsync(new(store, store), first));
            winner = Assert.Single(await store.GetGenerationHistoryAsync(1));
            next = await tree.ReserveAsync(store, secondExecution: true);
        }

        string candidate = Assert.Single(Directory.GetDirectories(tree.Private));
        Assert.Equal(winner.Result?.ManifestHash, AssertCandidate(candidate, new() { [output] = earlierBytes }));
        string manifest = Path.Combine(candidate, "manifest.json");
        string payload = Path.Combine(candidate, "00000000");
        string outside = Path.Combine(tree.Root, "outside");
        switch (damage)
        {
            case "missing manifest": File.Delete(manifest); break;
            case "manifest digest mismatch":
                // Trailing whitespace changes the digest without changing the JSON or candidate inventory.
                File.AppendAllText(manifest, "\n");
                break;
            case "missing payload": File.Delete(payload); break;
            case "changed payload": File.WriteAllBytes(payload, "ABCDEF"u8.ToArray()); break;
            case "extra payload": File.WriteAllText(Path.Combine(candidate, "00000001"), "not listed"); break;
            case "redirected candidate":
                Directory.Move(candidate, outside);
                RedirectTestSupport.CreateDirectoryRedirect(candidate, outside, junction: true);
                break;
            case "linked payload":
                File.Move(payload, outside);
                Assert.True(CreateHardLink(payload, outside, IntPtr.Zero));
                break;
        }

        tree.Write(output, "1234"u8.ToArray());
        await using var reopened = tree.OpenStore();
        bool started = false;
        var service = new ArtifactSealService(reopened, reopened, collectionStarted: () => started = true);
        Assert.False(await tree.SealAsync(service, next));
        Assert.False(started);
        Assert.Equal(candidate, Assert.Single(Directory.GetFileSystemEntries(tree.Private)));
        var history = await reopened.GetGenerationHistoryAsync(1);
        Assert.Equal(winner, Assert.Single(history, row => row.GenerationId == winner.GenerationId));
        var unfinished = Assert.Single(history, row => row.GenerationId == next);
        Assert.Null(unfinished.Result);
        Assert.Null(unfinished.FinishedAt);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr securityAttributes);

    private static string AssertCandidate(string candidate, Dictionary<string, byte[]> expected)
    {
        byte[] manifest = File.ReadAllBytes(Path.Combine(candidate, "manifest.json"));
        using var json = JsonDocument.Parse(manifest);
        Assert.Equal(1, json.RootElement.GetProperty("Version").GetInt32());
        Assert.True(Guid.TryParseExact(json.RootElement.GetProperty("CandidateId").GetString(), "N", out _));
        string digest = Digest(manifest);
        Assert.Equal(digest, Path.GetFileName(candidate));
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
        return digest;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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
        internal ArtifactPolicySnapshot Policy { get; }
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "seal-" + Guid.NewGuid().ToString("N"));
        internal string Private { get; }
        internal string Source { get; }
        private ArtifactStorageBoundaries Boundaries { get; }
        private string Database => Path.Combine(Root, "runs.db");

        internal TempTree(long maxGenerationBytes = 10)
        {
            Policy = ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig
            {
                Enabled = true, MaxFileBytes = maxGenerationBytes, MaxGenerationBytes = maxGenerationBytes, MaxRunBytes = 10,
                Projects = new() { ["app"] = new() { Project = "App.csproj", BaselineInputs = ["out/baseline.txt"] } },
                AllowedDestinations = ["out/*.txt"], ProtectedPaths = ["out/baseline.txt"], AllowedExtensions = [".txt"]
            });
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
                       (3,1,'implement','implement','model','Running','2026',2,2),
                       (4,1,'implement','implement','model','Running','2026',3,3);
                """;
            await cmd.ExecuteNonQueryAsync();
            await store.CaptureArtifactPolicyAsync(1, Policy);
            await store.CaptureArtifactPolicyAsync(2, Policy);
        }

        internal async Task<string> ReserveAsync(SqliteRunStore store, long run = 1, bool secondExecution = false,
            string mode = "current", bool thirdExecution = false)
        {
            int number = thirdExecution ? 3 : secondExecution ? 2 : 1;
            long execution = number == 1 ? run : number + 1;
            var reservation = await store.ReserveGenerationAsync(new(run, number, number, execution,
                Policy.Revision, "app", "Example.Tests.Method", mode, new string('a', 40)));
            Assert.NotNull(reservation.GenerationId);
            return reservation.GenerationId;
        }

        internal void Write(string name, byte[] bytes)
        {
            string path = Path.Combine(Source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        internal Task<bool> SealAsync(ArtifactSealService service, string id, long run = 1, bool extended = false) =>
            service.SealAsync(run, id, Source, extended ? @"\\?\" + Private : Private, Boundaries, Fingerprint, InputHash, GenerationMethodEvidence.Completed);

        public void Dispose()
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
            SqliteConnection.ClearPool(conn);
            RedirectTestSupport.DeleteTree(Root);
        }
    }
}
