using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;

namespace CFactory.Host;

public sealed class FactoryNotRunningException() : Exception("Factory is not running.");

public sealed class FactoryApiException(string message) : Exception(message);

public enum StopOutcome { Stopping, NotFound, AlreadyFinished }

/// <summary>Thin HTTP client of the factory API on 127.0.0.1.</summary>
public sealed class FactoryClient : IDisposable
{
    private readonly HttpClient _http;

    public FactoryClient(int port, TimeSpan? timeout = null) =>
        _http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = timeout ?? TimeSpan.FromSeconds(10),
        };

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

    public async Task<RunDto> SubmitAsync(SubmitRequest request, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => _http.PostAsJsonAsync("/api/runs", request, ct), ct);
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

    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (IsConnectionProblem(ex, ct))
        {
            throw new FactoryNotRunningException();
        }
    }

    // A refused connection or a request timeout both mean "no factory answering"; a caller cancel is not one.
    private static bool IsConnectionProblem(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested);
}
