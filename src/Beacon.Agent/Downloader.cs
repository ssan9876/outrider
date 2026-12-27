using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace Beacon.Agent;

/// <summary>The server ended the deployment. Nothing has been installed yet.</summary>
public sealed class DeploymentEndedException : Exception;

/// <summary>
/// Fetches an installer and proves that it is the signed one. An interrupted download continues where it stopped, also after a
/// restart. Portable, so it is tested on any system.
/// </summary>
/// <param name="progress">Is told what is happening every few seconds. It throws <see cref="DeploymentEndedException"/> to stop.</param>
public sealed class Downloader(ServerClient client, string directory, Func<string, Task> progress)
{
    /// <summary>Gives up after this long without receiving anything, so that the device is free for other work.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Stalled = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromSeconds(5);

    /// <returns>The path of the complete, checked file.</returns>
    public async Task<string> FetchAsync(string url, string sha256, long size, CancellationToken stop)
    {
        Directory.CreateDirectory(directory);
        var done = Path.Combine(directory, sha256);
        if (File.Exists(done) && await HashAsync(done, stop) == sha256) return done;
        File.Delete(done);
        var part = done + ".part";
        var quiet = Stopwatch.StartNew();
        var damaged = false;
        while (true)
        {
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            string problem;
            try
            {
                if (have < size) await ReceiveAsync(url, part, have, size, quiet, stop);
                if (new FileInfo(part).Length == size)
                {
                    if (await HashAsync(part, stop) == sha256)
                    {
                        File.Move(part, done, overwrite: true);
                        return done;
                    }
                    File.Delete(part);
                    if (damaged) throw new InvalidDataException("The downloaded file does not match the approved one, so it was not used.");
                    damaged = true; // Perhaps a leftover from before a crash. One fresh start settles it.
                    continue;
                }
                problem = "The connection closed early.";
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { throw new DeploymentEndedException(); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { throw new InvalidDataException("The server no longer has this file."); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                quiet.Restart(); // The server is there but busy with other devices.
                await progress("Waiting to download");
                await Task.Delay(Pause * (0.75 + Random.Shared.NextDouble() / 2), stop);
                continue;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or RejectedException || (e is OperationCanceledException && !stop.IsCancellationRequested))
            {
                if (IsDiskFull(e)) throw;
                problem = e is OperationCanceledException ? "The server stopped answering." : (e.InnerException ?? e).Message;
            }
            if (quiet.Elapsed > Patience) throw new IOException($"The download did not finish. {problem}");
            await progress("Waiting for the connection");
            await Task.Delay(Pause, stop);
        }
    }

    private async Task ReceiveAsync(string url, string part, long have, long size, Stopwatch quiet, CancellationToken stop)
    {
        using var response = await client.GetAsync(url, have, stop);
        var resumed = response.StatusCode == HttpStatusCode.PartialContent;
        await using var file = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
        await using var body = await response.Content.ReadAsStreamAsync(stop);
        var buffer = new byte[1 << 17];
        var received = resumed ? have : 0;
        var reported = Stopwatch.StartNew();
        await progress(Percent(received, size));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        while (true)
        {
            limit.CancelAfter(Stalled);
            var count = await body.ReadAsync(buffer, limit.Token);
            if (count == 0) return;
            if ((received += count) > size) throw new InvalidDataException("The server sent a different file than the approved one.");
            await file.WriteAsync(buffer.AsMemory(0, count), stop);
            quiet.Restart();
            if (reported.Elapsed < ReportEvery) continue;
            await progress(Percent(received, size));
            reported.Restart();
        }
    }

    private static string Percent(long received, long size) => $"Downloading, {100 * received / Math.Max(size, 1)}%";

    private static bool IsDiskFull(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 112 or 39;

    private static async Task<string> HashAsync(string path, CancellationToken stop)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, stop));
    }
}
