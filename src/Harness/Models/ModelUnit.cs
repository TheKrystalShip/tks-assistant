using System.Diagnostics;

namespace TheKrystalShip.Harness.Models;

/// <summary>The model server as its host runs it: what stops it and starts it. Only a process that ends returns its video memory.</summary>
internal interface IModelUnit
{
    /// <summary>Whether it runs, or is on its way up.</summary>
    Task<bool> RunsAsync(CancellationToken cancellationToken);

    /// <summary>Stops it and returns once its process has ended; false when it would not.</summary>
    Task<bool> StopAsync(CancellationToken cancellationToken);

    /// <summary>Starts it and returns once it answers requests; false when it would not.</summary>
    Task<bool> StartAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A systemd unit driven through <c>systemctl</c>, as the account the harness runs as. The host grants that account the start
/// and stop of this one unit (deploy/harness/polkit), and a unit counts as started once the model is loaded.
/// </summary>
internal sealed class SystemdUnit(string unit, ILogger<SystemdUnit> logger) : IModelUnit
{
    private const string Systemctl = "/usr/bin/systemctl";

    public async Task<bool> RunsAsync(CancellationToken cancellationToken)
    {
        var (_, said) = await RunAsync(["show", "--property=ActiveState", "--value", unit], cancellationToken);
        return said.Trim() is "active" or "activating" or "reloading";
    }

    public Task<bool> StopAsync(CancellationToken cancellationToken) => DoAsync("stop", cancellationToken);

    public Task<bool> StartAsync(CancellationToken cancellationToken) => DoAsync("start", cancellationToken);

    private async Task<bool> DoAsync(string verb, CancellationToken cancellationToken)
    {
        var (exit, said) = await RunAsync(["--no-ask-password", verb, unit], cancellationToken);
        if (exit == 0)
            return true;
        logger.LogWarning("systemctl {Verb} {Unit} failed ({Exit}): {Said}", verb, unit, exit, said.Trim());
        return false;
    }

    private static async Task<(int Exit, string Said)> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Systemctl, arguments)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            },
        };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return (process.ExitCode, await output + await error);
        }
        catch (OperationCanceledException)
        {
            // systemd goes on with what it was asked; only the wait for it ends.
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }
    }
}
