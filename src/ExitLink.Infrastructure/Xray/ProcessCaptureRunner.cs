using System.Diagnostics;

namespace ExitLink.Infrastructure.Xray;

internal sealed record ProcessCaptureResult(
    int ProcessId,
    int ExitCode,
    string StandardOutput,
    string StandardError);

internal static class ProcessCaptureRunner
{
    public static async Task<ProcessCaptureResult> RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start process: {startInfo.FileName}");

        var processId = process.Id;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            KillProcessTree(process);
            await WaitForExitAfterKillAsync(process);
            await ObserveOutputTasksAsync(stdoutTask, stderrTask);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask);

        return new ProcessCaptureResult(processId, process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited between HasExited and Kill.
        }
    }

    private static async Task WaitForExitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // The process was already gone.
        }
    }

    private static async Task ObserveOutputTasksAsync(params Task<string>[] outputTasks)
    {
        try
        {
            await Task.WhenAll(outputTasks);
        }
        catch
        {
            // Cancellation is the primary failure; output-drain failures add no actionable context.
        }
    }
}
