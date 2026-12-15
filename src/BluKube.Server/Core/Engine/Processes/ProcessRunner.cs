using System.ComponentModel;
using System.Diagnostics;

namespace BluKube.Server.Core.Engine.Processes;

public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// Runs a short-lived tool to completion and captures its output. The process
/// is killed if the call is cancelled or exceeds its timeout.
/// </summary>
internal static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Start(psi);
        proc.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdout = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(proc);
            if (ct.IsCancellationRequested)
                throw;
            throw new TimeoutException(
                $"{Path.GetFileName(fileName)} did not finish within {timeout.TotalSeconds:0}s."
            );
        }

        return new ProcessResult(proc.ExitCode, await stdout, await stderr);
    }

    /// <summary>
    /// Starts <paramref name="psi"/>, turning "executable not found" into a
    /// message that names the tool instead of a bare Win32 error.
    /// </summary>
    public static Process Start(ProcessStartInfo psi)
    {
        try
        {
            return Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start {psi.FileName}.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not start '{psi.FileName}': {ex.Message}. Is it installed and on PATH?",
                ex
            );
        }
    }

    public static void Kill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already gone.
        }
    }
}
