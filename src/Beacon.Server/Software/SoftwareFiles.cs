using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Beacon.Contracts;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Software;

/// <summary>Stores installers in the data directory, named after their SHA-256, and limits how fast devices download them.</summary>
public sealed partial class SoftwareFiles : BackgroundService
{
    public const long MaxSize = 10L * 1024 * 1024 * 1024;
    /// <summary>Space that must stay free on the server's disk, because the database may share it.</summary>
    private const long Reserve = 512L * 1024 * 1024;
    /// <summary>An upload whose form was never saved is removed after this time.</summary>
    private static readonly TimeSpan KeepUnused = TimeSpan.FromDays(1);

    private readonly string _directory;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SoftwareFiles> _log;
    private readonly SemaphoreSlim _places;
    private readonly double _bytesPerSecond;
    private readonly Lock _pace = new();
    private DateTime _nextFree = DateTime.MinValue;

    public SoftwareFiles(ServerOptions options, IServiceScopeFactory scopes, ILogger<SoftwareFiles> log)
    {
        (_scopes, _log) = (scopes, log);
        _directory = Directory.CreateDirectory(Path.Combine(options.DataDirectory, "packages")).FullName;
        _places = new SemaphoreSlim(options.SimultaneousDownloads);
        _bytesPerSecond = options.DownloadMegabitsPerSecond * 125_000.0;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Hash();

    private string PathOf(string sha256) => Hash().IsMatch(sha256) ? Path.Combine(_directory, sha256) : throw new ArgumentException("Not a hash.", nameof(sha256));
    public bool Exists(string? sha256) => sha256 is not null && Hash().IsMatch(sha256) && File.Exists(PathOf(sha256));
    public long Size(string sha256) => new FileInfo(PathOf(sha256)).Length;

    /// <summary>Returns null when the disk has too little space.</summary>
    public async Task<(string Sha256, long Size)?> SaveAsync(Stream source, long length, CancellationToken cancel)
    {
        if (new DriveInfo(_directory).AvailableFreeSpace < length + Reserve) return null;
        var temporary = Path.Combine(_directory, $"{Guid.NewGuid():N}.upload");
        try
        {
            long size = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                var buffer = new byte[1 << 16];
                while (await source.ReadAsync(buffer, cancel) is > 0 and var count)
                {
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), cancel);
                    size += count;
                }
            }
            var name = Convert.ToHexStringLower(hash.GetHashAndReset());
            // The same content may be in use by a download right now, so an existing file is kept.
            if (File.Exists(PathOf(name))) File.SetLastWriteTimeUtc(PathOf(name), DateTime.UtcNow);
            else File.Move(temporary, PathOf(name));
            return (name, size);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Returns null when the allowed number of devices is already downloading.</summary>
    public Stream? OpenForDevice(string sha256) => OpenPathForDevice(PathOf(sha256));

    public Stream? OpenPathForDevice(string path)
    {
        if (!_places.Wait(0)) return null;
        try { return new PacedStream(File.Open(path, new FileStreamOptions { Options = FileOptions.Asynchronous | FileOptions.SequentialScan, Share = FileShare.Read | FileShare.Delete }), this); }
        catch
        {
            _places.Release();
            throw;
        }
    }

    /// <summary>All downloads share one queue: every block moves the time at which the next one may be sent.</summary>
    private TimeSpan Reserved(int bytes)
    {
        if (_bytesPerSecond <= 0) return TimeSpan.Zero;
        lock (_pace)
        {
            var now = DateTime.UtcNow;
            if (_nextFree < now) _nextFree = now;
            var wait = _nextFree - now;
            _nextFree += TimeSpan.FromSeconds(bytes / _bytesPerSecond);
            return wait;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try { await CleanAsync(DateTimeOffset.UtcNow, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { _log.LogWarning("Unused installers could not be removed: {Message}", e.Message); }
        } while (await timer.WaitForNextTickAsync(stop).AsTask().ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default));
    }

    /// <summary>Removes files that no package and no open deployment needs.</summary>
    public async Task CleanAsync(DateTimeOffset now, CancellationToken cancel)
    {
        var old = Directory.EnumerateFiles(_directory).Where(f => File.GetLastWriteTimeUtc(f) < (now - KeepUnused).UtcDateTime).ToList();
        if (old.Count == 0) return;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
        var used = (await db.Packages.Where(p => p.Sha256 != null).Select(p => p.Sha256!).ToListAsync(cancel)).ToHashSet();
        foreach (var software in await db.Jobs.Where(j => j.Software != null && j.EndedAt == null && j.ExpiresAt > now).Select(j => j.Software!).ToListAsync(cancel))
            if (SoftwareOrder.Parse(software).Sha256 is { } hash) used.Add(hash);
        foreach (var file in old.Where(f => !used.Contains(Path.GetFileName(f)))) File.Delete(file);
    }

    private sealed class PacedStream(FileStream file, SoftwareFiles owner) : Stream
    {
        private int _released;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            var count = await file.ReadAsync(buffer, cancel);
            var wait = owner.Reserved(count);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancel);
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) => ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                file.Dispose();
                owner._places.Release();
            }
            base.Dispose(disposing);
        }
    }
}
