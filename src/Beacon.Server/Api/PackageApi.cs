using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Agents;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.AspNetCore.Http.Features;

namespace Beacon.Server.Api;

public sealed record CreatePackageRequest(string Name, int MaxUses, int ValidDays, bool RequireApproval, List<string>? Tags, List<string>? Architectures, bool ApproveFromDirectory = false, bool Continuous = false);

/// <summary>Builds the package that an imaging tool or administrator runs on each device: a zip, or a tar.gz when it is only for Linux.</summary>
public static class PackageApi
{
    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/packages/options", (AgentRollout agents) => new { architectures = AgentRollout.Architectures.Where(a => File.Exists(agents.Path(a))), agentVersion = agents.Version });
        admin.MapPost("/packages", Create);
    }

    private static async Task<IResult> Create(CreatePackageRequest request, BeaconDb db, ServerOptions options, CertificateAuthority ca, AgentRollout agents, HttpContext http)
    {
        var chosen = AgentRollout.Architectures.Intersect(request.Architectures ?? []).ToList();
        if (chosen.Count == 0) return AdminApi.Problem("Choose at least one processor type.");
        if (chosen.Find(a => !File.Exists(agents.Path(a))) is { } missing)
            return AdminApi.Problem($"The server has no {missing} agent installer in its agents folder.", 409);
        var (error, config) = await AdminApi.AddKey(new CreateKeyRequest(request.Name, request.MaxUses, request.ValidDays, request.RequireApproval, request.Tags, request.ApproveFromDirectory, request.Continuous),
            db, options, ca, http, $"install package ({string.Join(", ", chosen)})");
        if (error is not null) return error;

        // Closing a zip entry makes a small synchronous write, even in the asynchronous API.
        if (http.Features.Get<IHttpBodyControlFeature>() is { } body) body.AllowSynchronousIO = true;
        // Streamed straight to the browser, so the enrollment key is never written to the server's disk.
        var settings = JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        var texts = new List<string>();
        if (chosen.Exists(a => !AgentRollout.IsLinux(a))) texts.AddRange(["install.cmd", "README.txt"]);
        if (chosen.Exists(AgentRollout.IsLinux)) texts.AddRange(["install.sh", "README-linux.txt"]);
        if (chosen.TrueForAll(AgentRollout.IsLinux))
            return Results.Stream(async output =>
            {
                await using var zipped = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
                await using var tar = new TarWriter(zipped);
                await Add(tar, "agent-config.json", settings, secret: true, http.RequestAborted);
                foreach (var name in texts) await Add(tar, name, Resource(name), secret: false, http.RequestAborted);
                foreach (var architecture in chosen) await tar.WriteEntryAsync(agents.Path(architecture), Folder + Path.GetFileName(agents.Path(architecture)), http.RequestAborted);
            }, "application/gzip", "outrider-agent-linux.tar.gz");
        return Results.Stream(async output =>
        {
            var cancel = http.RequestAborted;
            await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8, cancel);
            await Add(zip, "agent-config.json", settings, cancel);
            foreach (var name in texts)
                await Add(zip, name, Resource(name), cancel);
            foreach (var architecture in chosen)
            {
                await using var source = File.OpenRead(agents.Path(architecture));
                await using var target = await zip.CreateEntry(Path.GetFileName(source.Name), CompressionLevel.Fastest).OpenAsync(cancel);
                await source.CopyToAsync(target, cancel);
            }
        }, "application/zip", "beacon-agent-package.zip");
    }

    private const string Folder = "outrider-agent/";

    private static async Task Add(TarWriter tar, string name, string content, bool secret, CancellationToken cancel)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | (secret ? 0 : UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, Folder + name) { DataStream = data, Mode = mode }, cancel);
    }

    private static async Task Add(ZipArchive zip, string name, string content, CancellationToken cancel)
    {
        await using var target = await zip.CreateEntry(name).OpenAsync(cancel);
        await target.WriteAsync(Encoding.UTF8.GetBytes(content), cancel);
    }

    /// <summary>Each system needs its own line endings, whichever one built the server.</summary>
    private static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(PackageApi).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().ReplaceLineEndings(name is "install.sh" or "README-linux.txt" ? "\n" : "\r\n");
    }
}
