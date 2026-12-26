using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.AspNetCore.Http.Features;

namespace Beacon.Server.Api;

public sealed record CreatePackageRequest(string Name, int MaxUses, int ValidDays, bool RequireApproval, List<string>? Tags, List<string>? Architectures, bool ApproveFromDirectory = false);

/// <summary>Builds the zip that an imaging tool or administrator runs on each PC.</summary>
public static class PackageApi
{
    private static readonly string[] Architectures = ["x64", "arm64"];
    private static readonly string AgentFolder = Path.Combine(AppContext.BaseDirectory, "agents");

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/packages/options", () => new { architectures = Architectures.Where(a => File.Exists(MsiPath(a))), agentVersion = AgentVersion() });
        admin.MapPost("/packages", Create);
    }

    private static string MsiPath(string architecture) => Path.Combine(AgentFolder, $"beacon-agent-{architecture}.msi");

    private static string? AgentVersion()
    {
        var file = Path.Combine(AgentFolder, "version.txt");
        return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    }

    private static async Task<IResult> Create(CreatePackageRequest request, BeaconDb db, ServerOptions options, CertificateAuthority ca, HttpContext http)
    {
        var chosen = Architectures.Intersect(request.Architectures ?? []).ToList();
        if (chosen.Count == 0) return AdminApi.Problem("Choose at least one processor type.");
        if (chosen.Find(a => !File.Exists(MsiPath(a))) is { } missing)
            return AdminApi.Problem($"The server has no {missing} agent installer in its agents folder.", 409);
        var (error, config) = await AdminApi.AddKey(new CreateKeyRequest(request.Name, request.MaxUses, request.ValidDays, request.RequireApproval, request.Tags, request.ApproveFromDirectory),
            db, options, ca, http, $"install package ({string.Join(", ", chosen)})");
        if (error is not null) return error;

        // Closing a zip entry makes a small synchronous write, even in the asynchronous API.
        if (http.Features.Get<IHttpBodyControlFeature>() is { } body) body.AllowSynchronousIO = true;
        // Streamed straight to the browser, so the enrollment key is never written to the server's disk.
        return Results.Stream(async output =>
        {
            var cancel = http.RequestAborted;
            await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8, cancel);
            await Add(zip, "agent-config.json", JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), cancel);
            foreach (var name in new[] { "install.cmd", "README.txt" })
                await Add(zip, name, Resource(name), cancel);
            foreach (var architecture in chosen)
            {
                await using var source = File.OpenRead(MsiPath(architecture));
                await using var target = await zip.CreateEntry(Path.GetFileName(source.Name), CompressionLevel.Fastest).OpenAsync(cancel);
                await source.CopyToAsync(target, cancel);
            }
        }, "application/zip", "beacon-agent-package.zip");
    }

    private static async Task Add(ZipArchive zip, string name, string content, CancellationToken cancel)
    {
        await using var target = await zip.CreateEntry(name).OpenAsync(cancel);
        await target.WriteAsync(Encoding.UTF8.GetBytes(content), cancel);
    }

    /// <summary>Command files need Windows line endings whichever system built the server.</summary>
    private static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(PackageApi).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\r\n");
    }
}
