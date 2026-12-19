using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using CFactory.Contracts;

namespace CFactory.Host;

public sealed class FactoryNotRunningException() : Exception("Factory is not running.");

public class FactoryApiException(string message) : Exception(message);

/// <summary>The connection to the factory broke while waiting for its answer.</summary>
public sealed class FactoryConnectionLostException(string reason)
    : FactoryApiException($"Lost the connection to the factory: {reason}");

/// <summary>The factory did not answer within the client's timeout; it may still be working.</summary>
public sealed class FactoryTimeoutException(TimeSpan timeout)
    : Exception($"The factory did not answer within {(int)timeout.TotalSeconds} seconds. It may still be working: check with cfactory status.");

public enum StopOutcome { Stopping, NotFound, AlreadyFinished }

/// <summary>Thin HTTP client of the factory API on 127.0.0.1.</summary>
public sealed class FactoryClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public FactoryClient(int port, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
        _http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = _timeout,
        };
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync("/api/health", ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (IsConnectionProblem(ex, ct))
        {
            return false;
        }
    }

    public Task<RunDto> SubmitAsync(SubmitRequest request, CancellationToken ct = default) =>
        SubmitAsync("/api/runs", request, ct);

    public Task<RunDto> SubmitGitHubIssueAsync(SubmitGitHubIssueRequest request, CancellationToken ct = default) =>
        SubmitAsync("/api/runs/github-issue", request, ct);

    private async Task<RunDto> SubmitAsync<T>(string route, T request, CancellationToken ct)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync(route, request, ct), ct);
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory rejected the run ({(int)response.StatusCode}).", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    public async Task<IReadOnlyList<RunDto>> ListRunsAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync("/api/runs", ct), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<RunDto>>(ct) ?? [];
    }

    public async Task<RunDetailDto?> GetRunAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync($"/api/runs/{id}", ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RunDetailDto>(ct);
    }

    public async Task<StopOutcome> StopRunAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/runs/{id}/stop", null, ct), ct);
        return response.StatusCode switch
        {
            HttpStatusCode.OK => StopOutcome.Stopping,
            HttpStatusCode.NotFound => StopOutcome.NotFound,
            HttpStatusCode.Conflict => StopOutcome.AlreadyFinished,
            _ => throw new FactoryApiException($"Factory answered {(int)response.StatusCode}."),
        };
    }

    /// <summary>Removes the worktree of a finished run and returns the run; null when the run does not exist.</summary>
    public async Task<RunDto?> CleanRunAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/runs/{id}/clean", null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Opens a draft pull request for a run and returns the run; null when it does not exist. Throws FactoryApiException with the reason or the command output on refusal or failure.</summary>
    public async Task<RunDto?> OpenPullRequestAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/runs/{id}/pull-request", null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Syncs the pull request outcome of one run, or of every non-final run when id is null. Null when the run does not exist; throws FactoryApiException when it has no pull request.</summary>
    public async Task<PrSyncResultDto?> SyncPullRequestsAsync(long? id, CancellationToken ct = default)
    {
        var url = id is null ? "/api/pr-sync" : $"/api/runs/{id}/pr-sync";
        using var response = await SendAsync(() => _http.PostAsync(url, null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<PrSyncResultDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Resumes a paused run at once; null when the run does not exist. Throws FactoryApiException when it is not paused.</summary>
    public async Task<RunDto?> ResumeRunAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/runs/{id}/resume", null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Sends review items back for a fix round; null when the run does not exist. Throws FactoryApiException on refusal.</summary>
    public async Task<RunDto?> FixRunAsync(long id, FixRequest request, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync($"/api/runs/{id}/fix", request, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Accepts a run whose review failed; null when the run does not exist. Throws FactoryApiException on refusal.</summary>
    public async Task<RunDto?> AcceptRunAsync(long id, string? note, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync($"/api/runs/{id}/accept", new AcceptRequest(note), ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Queues a failed or stopped run again; null when the run does not exist. Throws FactoryApiException on refusal.</summary>
    public async Task<RunDto?> RetryRunAsync(long id, string? note, CancellationToken ct = default,
        string? mode = null, RecoverySourceDto? source = null, string? model = null)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync($"/api/runs/{id}/retry", new RetryRequest(note, mode, source, model), ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Unblocks a Blocked run; null when the run does not exist. Throws FactoryApiException on refusal.</summary>
    public async Task<RunDto?> UnblockRunAsync(long id, string? note, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync($"/api/runs/{id}/unblock", new UnblockRequest(note), ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Queues a run that implements a run needing clarification; null when the run does not exist.</summary>
    public async Task<RunDto?> ProceedRunAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/runs/{id}/proceed", null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<RunDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>The proposal of a run; null when the run does not exist. Throws FactoryApiException with the reason when it has none.</summary>
    public async Task<ProposalDto?> GetProposalAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync($"/api/runs/{id}/proposal", ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<ProposalDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>The factory metrics for a filter. Throws FactoryApiException when the factory refuses the filter.</summary>
    public async Task<MetricsDto> GetMetricsAsync(MetricsQuery query, CancellationToken ct = default)
    {
        var parts = new List<string>();
        if (query.Repo is not null) parts.Add("repo=" + Uri.EscapeDataString(query.Repo));
        if (query.Model is not null) parts.Add("model=" + Uri.EscapeDataString(query.Model));
        if (query.Since is { } since) parts.Add("since=" + since.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        if (query.Until is { } until) parts.Add("until=" + until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        if (query.IncludeBench) parts.Add("includeBench=true");
        var url = "/api/metrics" + (parts.Count == 0 ? "" : "?" + string.Join("&", parts));
        using var response = await SendAsync(() => _http.GetAsync(url, ct), ct);
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<MetricsDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Queues a benchmark. Throws FactoryApiException with the reason when the factory refuses it.</summary>
    public async Task<BenchStartedDto> StartBenchAsync(BenchStartRequest request, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync("/api/bench", request, ct), ct);
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<BenchStartedDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    public async Task<IReadOnlyList<BenchSummaryDto>> ListBenchesAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync("/api/bench", ct), ct);
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<List<BenchSummaryDto>>(ct) ?? [];
    }

    /// <summary>The report of a benchmark; null when it does not exist.</summary>
    public async Task<BenchReportDto?> GetBenchAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync($"/api/bench/{id}", ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<BenchReportDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>A benchmark compared with another; null when either does not exist.</summary>
    public async Task<BenchCompareDto?> CompareBenchAsync(long id, long other, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.GetAsync($"/api/bench/{id}/compare/{other}", ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<BenchCompareDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    /// <summary>Stops the queued and running runs of a benchmark; null when it does not exist.</summary>
    public async Task<BenchStopDto?> StopBenchAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync($"/api/bench/{id}/stop", null, ct), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new FactoryApiException(await ReadErrorAsync(response, $"Factory answered {(int)response.StatusCode}.", ct));
        return await response.Content.ReadFromJsonAsync<BenchStopDto>(ct) ?? throw new FactoryApiException("Factory sent an empty response.");
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsync("/api/shutdown", null, ct), ct);
        if (!response.IsSuccessStatusCode) throw new FactoryApiException($"Factory answered {(int)response.StatusCode}.");
    }

    /// <summary>The "error" text of a JSON error body, else the fallback.</summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, string fallback, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<ErrorBody>(ct);
            return string.IsNullOrWhiteSpace(body?.Error) ? fallback : body.Error;
        }
        catch (System.Text.Json.JsonException)
        {
            return fallback;
        }
    }

    private sealed record ErrorBody(string? Error);

    public void Dispose() => _http.Dispose();

    private async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            return await send();
        }
        catch (HttpRequestException ex) when (IsRefused(ex))
        {
            throw new FactoryNotRunningException();
        }
        catch (HttpRequestException ex)
        {
            throw new FactoryConnectionLostException(ex.Message);
        }
        catch (Exception ex) when (IsTimeout(ex, ct))
        {
            throw new FactoryTimeoutException(_timeout);
        }
    }

    // Only a refused connection means that no factory is listening.
    private static bool IsRefused(HttpRequestException ex) =>
        ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused };

    // The HttpClient timeout surfaces as a cancel the caller did not ask for.
    private static bool IsTimeout(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && !ct.IsCancellationRequested;

    private static bool IsConnectionProblem(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || IsTimeout(ex, ct);
}
