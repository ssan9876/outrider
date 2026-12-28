using System.Diagnostics;
using System.Text;
using Beacon.Contracts;

namespace Beacon.Agent;

/// <summary>Runs one script or command as the service account and collects what it prints.</summary>
public static partial class ScriptRunner
{
    /// <param name="stop">The service is stopping.</param>
    /// <param name="cancel">An administrator wants the script to end.</param>
    private static async Task<JobResult> RunAsync(ProcessStartInfo start, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel)
    {
        (start.UseShellExecute, start.CreateNoWindow, start.RedirectStandardInput, start.RedirectStandardOutput, start.RedirectStandardError) = (false, true, true, true, true);
        start.StandardOutputEncoding = start.StandardErrorEncoding = new UTF8Encoding(false);
        // The service is a single-file program; its own runtime settings must not leak into scripts that start .NET programs.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);

        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The command did not start.");
        process.StandardInput.Close(); // A script that waits for typing fails at once instead of hanging.
        var output = new OutputBuffer(maxOutput);
        var reading = Task.WhenAll(output.ReadAsync(process.StandardOutput), output.ReadAsync(process.StandardError));

        string? error = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop, cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            error = cancel.IsCancellationRequested ? "Stopped by an administrator while it was running." : $"Stopped after {timeoutSeconds} seconds, its time limit.";
            KillAll(process);
            await process.WaitForExitAsync(stop).WaitAsync(TimeSpan.FromSeconds(10), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        // A program the script left running can keep the output open for ever, so this does not wait for long.
        await reading.WaitAsync(TimeSpan.FromSeconds(5), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var (text, truncated) = output.Take();
        return new JobResult(error is null ? process.ExitCode : null, text, truncated, error, clock.ElapsedMilliseconds, Cancelled: error is not null && cancel.IsCancellationRequested);
    }

    /// <summary>Output and errors in the order they arrive, up to a limit. The rest is read and dropped, so the script never blocks.</summary>
    private sealed class OutputBuffer(int max)
    {
        private readonly StringBuilder _text = new();
        private readonly Lock _gate = new();
        private bool _truncated;

        public async Task ReadAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer) is > 0 and var count)
                lock (_gate)
                {
                    var room = Math.Min(count, max - _text.Length);
                    _text.Append(buffer, 0, room);
                    _truncated |= room < count;
                }
        }

        public (string Text, bool Truncated) Take() { lock (_gate) return (_text.ToString(), _truncated); }
    }
}
