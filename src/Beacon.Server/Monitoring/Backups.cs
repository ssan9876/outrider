using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Npgsql;

namespace Beacon.Server.Monitoring;

/// <summary>
/// One file holds the database, the certificate authority and the settings. Whoever has it can impersonate this server, so only the
/// service's account can read it. Installers of the software library are copied next to it once, because they never change.
/// </summary>
public sealed class Backups(ServerOptions options)
{
    private const string Prefix = "outrider-", Suffix = ".tar.gz";
    private static readonly string[] Skipped = ["backups", "packages", "setup-token.txt"];
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>On Windows a folder of our own inside the chosen one, because its permissions are closed to other people.</summary>
    public string Folder => options.BackupFolder.Length == 0 ? Path.Combine(options.DataDirectory, "backups")
        : OperatingSystem.IsWindows() && !IsShare(options.BackupFolder) ? Path.Combine(options.BackupFolder, "Outrider") : options.BackupFolder;

    /// <summary>The service uses the computer's account on a share and cannot set permissions for that, so there the share's own permissions count.</summary>
    private static bool IsShare(string path) => path.StartsWith(@"\\", StringComparison.Ordinal);

    public List<FileInfo> List() => !Directory.Exists(Folder) ? []
        : [.. new DirectoryInfo(Folder).EnumerateFiles(Prefix + "*" + Suffix).OrderByDescending(f => f.LastWriteTimeUtc)];

    public async Task<FileInfo> CreateAsync(CancellationToken cancel)
    {
        await _turn.WaitAsync(cancel);
        try
        {
            CreatePrivate(Folder);
            string path;
            // Someone who clicks twice gets two backups, not an error about the name.
            while (File.Exists(path = Path.Combine(Folder, $"{Prefix}{DateTime.Now:yyyyMMdd-HHmmss}{Suffix}"))) await Task.Delay(200, cancel);
            var work = Path.Combine(Folder, $"work-{Guid.NewGuid():N}");
            CreatePrivate(work);
            try
            {
                var dump = Path.Combine(work, "database.dump");
                await RunAsync("pg_dump", ["--format=custom", "--no-owner", "--no-privileges", "--file", dump], cancel);
                await File.WriteAllTextAsync(Path.Combine(work, "version.txt"), ServerVersion, cancel);
                await using (var file = new FileStream(path + ".part", Private(FileMode.Create)))
                await using (var zip = new GZipStream(file, CompressionLevel.Fastest))
                await using (var tar = new TarWriter(zip))
                {
                    await tar.WriteEntryAsync(dump, "database.dump", cancel);
                    await tar.WriteEntryAsync(Path.Combine(work, "version.txt"), "version.txt", cancel);
                    foreach (var item in new DirectoryInfo(options.DataDirectory).EnumerateFileSystemInfos().Where(i => !Skipped.Contains(i.Name) && !i.Name.StartsWith("restore-") && i.FullName != Path.GetFullPath(Folder)))
                        foreach (var source in item is DirectoryInfo directory ? directory.EnumerateFiles("*", SearchOption.AllDirectories) : [(FileInfo)item])
                            await tar.WriteEntryAsync(source.FullName, "data/" + Path.GetRelativePath(options.DataDirectory, source.FullName).Replace('\\', '/'), cancel);
                }
                File.Move(path + ".part", path);
            }
            finally
            {
                Directory.Delete(work, true);
                File.Delete(path + ".part");
            }
            CopyLibrary(Path.Combine(options.DataDirectory, "packages"), Path.Combine(Folder, "packages"), remove: true);
            foreach (var old in List().Skip(options.BackupsToKeep)) old.Delete();
            return new FileInfo(path);
        }
        finally { _turn.Release(); }
    }

    /// <summary>The command "restore". The service must be stopped.</summary>
    public async Task RestoreAsync(string path, Action<string> say, CancellationToken cancel)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new InvalidOperationException($"{path} does not exist.");
        if (await IsRunningAsync()) throw new InvalidOperationException("The server is still running. Stop its service first.");
        var work = Path.Combine(options.DataDirectory, $"restore-{Guid.NewGuid():N}");
        CreatePrivate(work);
        try
        {
            await using (var file = File.OpenRead(path))
            await using (var zip = new GZipStream(file, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(zip, work, overwriteFiles: false, cancel); // Refuses names that point outside the folder.
            var version = (await File.ReadAllTextAsync(Path.Combine(work, "version.txt"), cancel)).Trim();
            if (Version.Parse(version) > Version.Parse(ServerVersion)) throw new InvalidOperationException($"This backup comes from version {version}. Install that version or a newer one first.");
            if (!File.Exists(Path.Combine(work, "data", "certs", "ca.key")))
                throw new InvalidOperationException("This backup has no certificate authority, so it is not complete.");
            await RunAsync("pg_restore", ["--list", Path.Combine(work, "database.dump")], cancel, connect: false); // Proves that it can be read, before anything is deleted.

            await using var connection = new NpgsqlConnection(options.Database);
            await connection.OpenAsync(cancel);
            await using (var tables = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", connection))
                if ((long)(await tables.ExecuteScalarAsync(cancel))! > 0) say($"The current state was saved first: {(await CreateAsync(cancel)).FullName}");
            await using (var clear = new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public", connection)) await clear.ExecuteNonQueryAsync(cancel);
            await RunAsync("pg_restore", ["--no-owner", "--no-privileges", "--single-transaction", "--exit-on-error", "--dbname", new NpgsqlConnectionStringBuilder(options.Database).Database!, Path.Combine(work, "database.dump")], cancel);

            // This server's own settings stay, because its database may have another address or password.
            foreach (var source in new DirectoryInfo(Path.Combine(work, "data")).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(options.DataDirectory, Path.GetRelativePath(Path.Combine(work, "data"), source.FullName));
                if (Path.GetFileName(target) == "settings.json" && File.Exists(target)) continue;
                CreatePrivate(Path.GetDirectoryName(target)!);
                source.MoveTo(target, overwrite: true);
            }
            File.Delete(Path.Combine(options.DataDirectory, "setup-token.txt"));
            CopyLibrary(Path.Combine(Path.GetDirectoryName(path)!, "packages"), Path.Combine(options.DataDirectory, "packages"), remove: false);
            say($"Restored the backup of version {version}. Start the service again. It brings the database up to date by itself.");
        }
        finally { Directory.Delete(work, true); }
    }

    private static string ServerVersion => typeof(Backups).Assembly.GetName().Version!.ToString(3);

    private async Task<bool> IsRunningAsync()
    {
        using var client = new System.Net.Sockets.TcpClient();
        try { await client.ConnectAsync("127.0.0.1", options.ConsolePort).WaitAsync(TimeSpan.FromSeconds(3)); return true; }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or TimeoutException) { return false; }
    }

    /// <summary>The files are named after their content, so one that exists is complete and current.</summary>
    private void CopyLibrary(string from, string to, bool remove)
    {
        if (!Directory.Exists(from)) return;
        CreatePrivate(to);
        foreach (var source in new DirectoryInfo(from).EnumerateFiles().Where(f => f.Name.Length == 64))
        {
            var target = Path.Combine(to, source.Name);
            if (File.Exists(target)) continue;
            source.CopyTo(target + ".part", overwrite: true);
            File.Move(target + ".part", target);
        }
        if (remove) foreach (var file in new DirectoryInfo(to).EnumerateFiles().Where(f => !File.Exists(Path.Combine(from, f.Name)))) file.Delete();
    }

    private void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            // Folders inside the data folder and inside our own one inherit their protection. Ours would otherwise be open to every user of
            // the server. It gets the data folder's permissions and not those of this account, because an administrator may run the command.
            if (folder != Folder || options.BackupFolder.Length == 0 || IsShare(folder) || Directory.Exists(folder)) Directory.CreateDirectory(folder);
            else
            {
                Directory.CreateDirectory(options.BackupFolder);
                var security = new System.Security.AccessControl.DirectorySecurity();
                security.SetSecurityDescriptorBinaryForm(new DirectoryInfo(options.DataDirectory).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), System.Security.AccessControl.AccessControlSections.Access);
                new DirectoryInfo(folder).Create(security);
            }
        }
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static FileStreamOptions Private(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private async Task RunAsync(string tool, string[] arguments, CancellationToken cancel, bool connect = true)
    {
        var database = new NpgsqlConnectionStringBuilder(options.Database);
        var start = new ProcessStartInfo(Find(tool), arguments) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        if (connect)
        {
            // Through the environment, so that the password is not visible in the list of processes.
            (start.Environment["PGHOST"], start.Environment["PGPORT"], start.Environment["PGUSER"], start.Environment["PGDATABASE"]) = (database.Host, database.Port.ToString(), database.Username, database.Database);
            if (database.Password is { Length: > 0 } password) start.Environment["PGPASSWORD"] = password;
        }
        Process process;
        try { process = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException($"{tool} was not found. Install the PostgreSQL client tools on this server, or set Beacon:PostgresTools to their folder."); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancel);
            var errors = await process.StandardError.ReadToEndAsync(cancel);
            await output;
            await process.WaitForExitAsync(cancel);
            if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} failed: {errors.Trim()}");
        }
    }

    private string Find(string tool)
    {
        if (OperatingSystem.IsWindows()) tool += ".exe";
        if (options.PostgresTools.Length > 0) return Path.Combine(options.PostgresTools, tool);
        if (!OperatingSystem.IsWindows()) return tool;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
        return Directory.Exists(installed) && Directory.EnumerateDirectories(installed).OrderByDescending(d => d.Length).ThenByDescending(d => d).Select(d => Path.Combine(d, "bin", tool)).FirstOrDefault(File.Exists) is { } path ? path : tool;
    }

    /// <summary>beacon-server backup | restore &lt;file&gt;</summary>
    public static async Task<int> CommandAsync(string[] args)
    {
        try
        {
            var options = ServerApp.ReadOptions();
            var backups = new Backups(options);
            if (args is ["backup"]) Console.WriteLine((await backups.CreateAsync(default)).FullName);
            else if (args is ["restore", var file]) await backups.RestoreAsync(file, Console.WriteLine, default);
            else { Console.Error.WriteLine("Usage: beacon-server backup | restore <file>"); return 2; }
            return 0;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { Console.Error.WriteLine("This file is damaged or not a backup."); return 1; }
        catch (Exception e) when (e is InvalidOperationException or IOException or NpgsqlException or UnauthorizedAccessException or FormatException) { Console.Error.WriteLine(e.Message); return 1; }
    }
}
