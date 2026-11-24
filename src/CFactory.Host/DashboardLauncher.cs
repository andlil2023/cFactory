using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Host;

/// <summary>Seam for starting the dashboard container, so `start` is testable without podman.</summary>
public interface IDashboardLauncher
{
    /// <summary>Ensures the dashboard container is running. Returns a warning text on failure, null on success. Never throws.</summary>
    Task<string?> EnsureRunningAsync(FactoryConfig config, CancellationToken ct);
}

public sealed class PodmanDashboardLauncher : IDashboardLauncher
{
    public const string ContainerName = "cfactory-dashboard";
    public const string ImageName = "cfactory-dashboard:local";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task<string?> EnsureRunningAsync(FactoryConfig config, CancellationToken ct)
    {
        try
        {
            var state = await RunPodmanAsync(["container", "inspect", "--format", "{{.State.Running}}", ContainerName], ct);
            if (state.ExitCode == 0 && state.Output.Trim() == "true") return null;

            var start = await RunPodmanAsync(["start", ContainerName], ct);
            if (start.ExitCode == 0) return null;

            var run = await RunPodmanAsync(
                ["run", "-d", "--name", ContainerName, "-p", $"127.0.0.1:{config.DashboardPort}:8080", ImageName], ct);
            if (run.ExitCode == 0) return null;

            return $"Dashboard container could not be started: {FirstLine(run.Error)}";
        }
        catch (Exception ex)
        {
            return $"Dashboard container could not be started: {ex.Message}";
        }
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unknown error";

    private static async Task<(int ExitCode, string Output, string Error)> RunPodmanAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("podman")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("podman did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
            throw new TimeoutException($"podman {args[0]} timed out after {Timeout.TotalSeconds:0} s.");
        }
    }
}
