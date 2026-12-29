using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Portal;
using Beacon.Server.Software;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

/// <param name="Sha256">Identifies a file uploaded before. Null when only a command runs.</param>
public sealed record PackageRequest(string Name, string? Version, string? Description, string? FileName, string? Sha256, string InstallCommand, string? UninstallCommand,
    Detection? Detection, List<int>? SuccessCodes, int TimeoutMinutes, DevicePlatform Platform = DevicePlatform.Windows);
/// <param name="ExpectedDevices">The number the person saw and confirmed; if the target has changed since then, nothing starts.</param>
/// <param name="Ongoing">Also covers devices that match the target later, until the deployment ends.</param>
public sealed record DeployRequest(Guid PackageId, bool Uninstall, TargetSpec Target, int ExpectedDevices, DateTimeOffset? StartsAt, int ExpiresMinutes,
    int? MaxConcurrent, int? StopAfterFailures, int Retries, int RetryMinutes = 30, bool Ongoing = false);

/// <summary>
/// The software library and deployments. Only administrators add software, because its commands run with full rights on devices.
/// Operators deploy what is in the library. A deployment is a job, so its results are read through <see cref="JobApi"/>.
/// </summary>
public static class SoftwareApi
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder operators, RouteGroupBuilder admin)
    {
        api.MapGet("/software", List);
        admin.MapPost("/software/files", Upload);
        admin.MapPost("/software", (PackageRequest r, BeaconDb db, SoftwareFiles files, HttpContext http) => Save(null, r, db, files, http));
        admin.MapPut("/software/{id:guid}", (Guid id, PackageRequest r, BeaconDb db, SoftwareFiles files, HttpContext http) => Save(id, r, db, files, http));
        admin.MapDelete("/software/{id:guid}", Delete);
        operators.MapPost("/deployments", Deploy);
    }

    private static async Task<IResult> List(BeaconDb db, HttpContext http)
    {
        var now = DateTimeOffset.UtcNow;
        var operate = http.User.IsInRole(nameof(UserRole.Operator)) || http.User.IsInRole(nameof(UserRole.Administrator));
        var open = await db.Jobs.Where(j => j.PackageId != null && j.EndedAt == null && j.ExpiresAt > now
            && (j.TargetJson != null || db.JobDevices.Any(t => t.JobId == j.Id && (t.Status == JobDeviceStatus.Waiting || t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running))))
            .GroupBy(j => j.PackageId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        return Results.Ok((await db.Packages.AsNoTracking().OrderBy(p => p.Name.ToLower()).ThenBy(p => p.Version).ToListAsync()).Select(p => new
        {
            p.Id, p.Platform, p.Name, p.Version, p.Description, p.FileName, p.FileSize, p.Sha256, canUninstall = p.UninstallCommand != null, p.SuccessCodes,
            // A command can contain a license key.
            installCommand = operate ? p.InstallCommand : null, uninstallCommand = operate ? p.UninstallCommand : null,
            detection = operate && p.DetectionJson is not null ? JsonSerializer.Deserialize<Detection>(p.DetectionJson, JsonSerializerOptions.Web) : null,
            offer = new { p.Offered, target = p.OfferTargetJson is null ? null : JsonSerializer.Deserialize<TargetSpec>(p.OfferTargetJson), groups = PortalService.Groups(p).Select(g => g.Name), approval = p.OfferApproval },
            timeoutMinutes = p.TimeoutSeconds / 60, p.UpdatedAt, p.UpdatedBy, openDeployments = open.GetValueOrDefault(p.Id),
        }));
    }

    /// <summary>Takes the raw file as the request body, so large installers go straight to disk.</summary>
    private static async Task<IResult> Upload(SoftwareFiles files, HttpContext http)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = SoftwareFiles.MaxSize;
        if (http.Request.ContentLength is not { } length || length == 0) return AdminApi.Problem("The file is empty.");
        if (length > SoftwareFiles.MaxSize) return AdminApi.Problem("The file is larger than 10 GB.", 413);
        return await files.SaveAsync(http.Request.Body, length, http.RequestAborted) is { } saved
            ? Results.Ok(new { saved.Sha256, saved.Size }) : AdminApi.Problem("The server's disk has too little free space for this file.", 507);
    }

    private static async Task<IResult> Save(Guid? id, PackageRequest request, BeaconDb db, SoftwareFiles files, HttpContext http)
    {
        if (AgentApi.Clean(request.Name, 100) is not { } name) return AdminApi.Problem("Enter a name.");
        if (!Enum.IsDefined(request.Platform)) return AdminApi.Problem("Unknown system.");
        var linux = request.Platform == DevicePlatform.Linux;
        var version = AgentApi.Clean(request.Version, 50) ?? "";
        if (Command(request.InstallCommand) is not { } install) return AdminApi.Problem("Enter an install command on one line, up to 2,000 characters.");
        var uninstall = Command(request.UninstallCommand);
        if (uninstall is null && !string.IsNullOrWhiteSpace(request.UninstallCommand)) return AdminApi.Problem("The uninstall command must be one line of up to 2,000 characters.");
        if (request.TimeoutMinutes is < 1 or > 240) return AdminApi.Problem("The time limit must be between 1 minute and 4 hours.");
        var codes = (request.SuccessCodes ?? []).Distinct().ToList();
        if (codes.Count > 20) return AdminApi.Problem("Enter at most 20 exit codes.");
        if ((request.Sha256 is null) != (request.FileName is null)) return AdminApi.Problem("Upload the file again.");
        if (request.Sha256 is not null && !files.Exists(request.Sha256)) return AdminApi.Problem("The uploaded file is no longer on the server. Upload it again.", 409);
        if (request.FileName is not null && !IsSafeName(request.FileName)) return AdminApi.Problem("Rename the file. Its name may be up to 150 characters and cannot contain \\ / : * ? \" < > | % & ^ or start or end with a space or dot.");
        if (linux && request.FileName?.IndexOfAny(['$', '`', '\'']) >= 0) return AdminApi.Problem("Rename the file. Its name cannot contain $, ` or ', because these have a meaning in a shell command.");
        if (request.Detection is { } d)
        {
            if (linux && d.Kind == DetectionKind.File && !d.Value.TrimStart().StartsWith('/')) return AdminApi.Problem("Enter the full path, starting with /.");
            if (linux && d.Kind == DetectionKind.File && !string.IsNullOrWhiteSpace(d.MinimumVersion)) return AdminApi.Problem("Files on Linux carry no version. Check for the package or use a script instead.");
            if (!Enum.IsDefined(d.Kind) || string.IsNullOrWhiteSpace(d.Value) || d.Value.Length > 20_000 || (d.Kind != DetectionKind.Script && d.Value.Length > 300))
                return AdminApi.Problem("Say what shows that the software is installed.");
            if (d.Kind == DetectionKind.Program && d.Value.Trim().Trim('*', '?', ' ').Length < 2) return AdminApi.Problem("The program name must contain at least two letters, or it would match everything.");
            if (!string.IsNullOrWhiteSpace(d.MinimumVersion) && Detection.Numbers(d.MinimumVersion) is not { Count: > 0 }) return AdminApi.Problem("The lowest version must start with a number, such as 25.01.");
        }
        if (await db.Packages.AnyAsync(p => p.Id != id && p.Platform == request.Platform && p.Name.ToLower() == name.ToLower() && p.Version.ToLower() == version.ToLower())) return AdminApi.Problem("This name and version already exist.", 409);

        var package = id is null ? null : await db.Packages.FindAsync(id);
        if (id is not null && package is null) return Results.NotFound();
        if (package is null) db.Packages.Add(package = new SoftwarePackage { Platform = request.Platform, Name = name, InstallCommand = install });
        if (package.Platform != request.Platform) return AdminApi.Problem("The system of a library entry cannot change. Add another one.", 409);
        (package.Name, package.Version, package.Description) = (name, version, AgentApi.Clean(request.Description, 300) ?? "");
        (package.FileName, package.Sha256, package.FileSize) = (request.FileName, request.Sha256, request.Sha256 is null ? 0 : files.Size(request.Sha256));
        (package.InstallCommand, package.UninstallCommand, package.SuccessCodes, package.TimeoutSeconds) = (install, uninstall, codes, request.TimeoutMinutes * 60);
        package.DetectionJson = request.Detection is not { } rule ? null : JsonSerializer.Serialize(rule with
        {
            Value = rule.Kind == DetectionKind.Script ? rule.Value.Replace("\0", "").ReplaceLineEndings(linux ? "\n" : "\r\n") : AgentApi.Clean(rule.Value, 300)!,
            MinimumVersion = rule.Kind == DetectionKind.Script ? null : AgentApi.Clean(rule.MinimumVersion, 50),
        }, JsonSerializerOptions.Web);
        (package.UpdatedAt, package.UpdatedBy) = (DateTimeOffset.UtcNow, http.Actor());
        db.AddAudit(http.Actor(), id is null ? "software.created" : "software.updated", Title(package), package.FileName is null ? "No file" : $"{package.FileName}, SHA-256 {package.Sha256}", http.ClientIp());
        await db.SaveChangesAsync();
        return Results.Ok(new { package.Id });
    }

    private static string? Command(string? text) =>
        text?.Replace("\0", "").Trim() is { Length: > 0 and <= 2000 } command && command.IndexOfAny(['\r', '\n']) < 0 ? command : null;

    /// <summary>The name is used on Windows devices and in commands, whichever system runs the server.</summary>
    private static bool IsSafeName(string name) => name.Length is > 0 and <= 150 && name.IndexOfAny([.. "\\/:*?\"<>|%&^"]) < 0 && !name.Any(char.IsControl)
        && name.Trim(' ', '.') == name;

    internal static string Title(SoftwarePackage p) => $"{p.Name} {p.Version}".Trim();

    private static async Task<IResult> Delete(Guid id, BeaconDb db, HttpContext http)
    {
        if (await db.Packages.FindAsync(id) is not { } package) return Results.NotFound();
        db.Packages.Remove(package);
        await db.PortalRequests.Where(r => r.PackageId == id && r.State == PortalRequestState.Waiting).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, PortalRequestState.Declined).SetProperty(r => r.DecidedAt, DateTimeOffset.UtcNow).SetProperty(r => r.DecidedBy, http.Actor()).SetProperty(r => r.Note, "No longer offered"));
        db.AddAudit(http.Actor(), "software.deleted", Title(package), ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Deploy(DeployRequest request, BeaconDb db, JobService jobs, SoftwareFiles files, HttpContext http)
    {
        if (await db.Packages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.PackageId) is not { } package) return AdminApi.Problem("That software is no longer in the library.", 404);
        var now = DateTimeOffset.UtcNow;
        var starts = request.StartsAt?.ToUniversalTime() is { } at && at > now ? at : (DateTimeOffset?)null;
        if (starts > now.AddDays(90)) return AdminApi.Problem("The start can be at most 90 days away.");
        if (request.ExpiresMinutes is < 5 or > 270 * 24 * 60) return AdminApi.Problem("A deployment can stay open between 5 minutes and 270 days.");
        if (request.MaxConcurrent is < 1 or > 10_000 || request.StopAfterFailures is < 1 or > 10_000) return AdminApi.Problem("Limits must be between 1 and 10,000.");
        if (request.Retries is < 0 or > 5 || request.RetryMinutes is < 1 or > 1440) return AdminApi.Problem("Choose up to 5 further attempts, 1 minute to 24 hours apart.");
        if (request.Ongoing && db.Limited) return AdminApi.Problem("Your account is limited to some groups, so it cannot include devices that match later.", 403);
        if (request.Ongoing && request.Target?.DeviceIds is not null) return AdminApi.Problem("Choose a group, rules or all devices to include devices that are added later.");

        var (found, text, problem) = await Targeting.ResolveAsync(db, request.Target, package.Platform);
        if (problem is not null) return AdminApi.Problem(problem);
        var devices = (await found!.Select(d => new { d.Id, d.Hostname }).ToListAsync()).Select(d => (d.Id, d.Hostname)).ToList();
        if (devices.Count == 0 && !request.Ongoing) return AdminApi.Problem($"No active {package.Platform} devices match.", 409);
        if (devices.Count != request.ExpectedDevices)
            return AdminApi.Problem($"The selection now matches {devices.Count:N0} devices instead of {request.ExpectedDevices:N0}. Check it and confirm again.", 409);

        var (job, reason) = Build(package, request.Uninstall, files, http.Actor(), text, request.ExpiresMinutes, starts, request.Retries, request.RetryMinutes);
        if (job is null) return AdminApi.Problem(reason!, 409);
        (job.MaxConcurrent, job.StopAfterFailures, job.TargetJson) = (request.MaxConcurrent, request.StopAfterFailures, request.Ongoing ? JsonSerializer.Serialize(request.Target) : null);
        db.AddAudit(http.Actor(), "deployment.started", job.Name, $"{devices.Count:N0} {(devices.Count == 1 ? "device" : "devices")}{(request.Ongoing ? " and later matches" : "")}. {text}", http.ClientIp());
        await jobs.CreateAsync(db, job, devices, http.RequestAborted, approval: true);
        return Results.Ok(new { job.Id });
    }

    /// <summary>The job for one deployment, or the reason why it is not possible.</summary>
    internal static (Job? Job, string? Problem) Build(SoftwarePackage package, bool uninstall, SoftwareFiles files, string actor, string target, int expiresMinutes,
        DateTimeOffset? starts = null, int retries = 0, int retryMinutes = 30)
    {
        var command = uninstall ? package.UninstallCommand : package.InstallCommand;
        if (command is null) return (null, "This software has no uninstall command.");
        // Removing software seldom needs the installer, but "msiexec /x file.msi" does.
        var file = package.FileName is not null && (!uninstall || SoftwareOrder.IsArchive(package.FileName, package.Platform == DevicePlatform.Linux)
            || command.Contains(package.FileName, StringComparison.OrdinalIgnoreCase));
        if (file && !files.Exists(package.Sha256)) return (null, "The installer is missing on the server. Upload it again.");
        var now = DateTimeOffset.UtcNow;
        return (new Job
        {
            Kind = JobKind.Deployment, Platform = package.Platform, Name = $"{(uninstall ? "Uninstall" : "Install")} {Title(package)}", Script = "", TimeoutSeconds = package.TimeoutSeconds, TargetText = target,
            CreatedAt = now, CreatedBy = actor, SignerPem = "", ExpiresAt = DateTimeOffset.FromUnixTimeSeconds((starts ?? now).AddMinutes(expiresMinutes).ToUnixTimeSeconds()),
            StartsAt = starts, Retries = retries, RetryMinutes = retryMinutes, PackageId = package.Id,
            Software = new SoftwareOrder(package.Name, package.Version, uninstall, file ? package.FileName : null, file ? package.FileSize : 0, file ? package.Sha256 : null, command,
                package.DetectionJson is null ? null : JsonSerializer.Deserialize<Detection>(package.DetectionJson, JsonSerializerOptions.Web), package.SuccessCodes, retries + 1).ToJson(),
        }, null);
    }
}
