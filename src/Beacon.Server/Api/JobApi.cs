using System.Security.Claims;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record GroupRequest(string Name, string? Description, List<Guid>? DeviceIds, List<GroupRule>? Rules);
public sealed record ScriptRequest(JobKind Kind, string Name, string? Description, string Body, int TimeoutSeconds, DevicePlatform Platform = DevicePlatform.Windows);
/// <param name="Software">Installing software needs a newer agent than running a script.</param>
public sealed record PreviewRequest(TargetSpec Target, bool Software = false, bool Patches = false, bool Portal = false, DevicePlatform? Platform = null);
/// <summary>
/// The script is a saved one (ScriptId), a built-in one (BuiltIn), or typed (Script, administrators only). ExpectedDevices is the
/// number the person saw and confirmed; if the target has changed since then, nothing starts.
/// </summary>
public sealed record StartRequest(JobKind Kind, Guid? ScriptId, string? BuiltIn, string? Name, string? Script, int? TimeoutSeconds, TargetSpec Target,
    int ExpectedDevices, int ExpiresMinutes = 60, int? MaxConcurrent = null, int? StopAfterFailures = null, DevicePlatform Platform = DevicePlatform.Windows);

/// <summary>
/// Device groups, saved scripts, questions and actions. Viewers can read questions and see how actions went. Operators ask
/// questions and run saved scripts. Only administrators write scripts, because a script can do anything on a device.
/// </summary>
public static class JobApi
{
    /// <summary>The first agent that can receive questions and actions.</summary>
    private static readonly Version MinimumAgent = new(0, 4);
    private const int MaxScript = 100_000;

    public static void Map(RouteGroupBuilder api, RouteGroupBuilder operators, RouteGroupBuilder admin)
    {
        api.MapGet("/groups", ListGroups);
        operators.MapPost("/groups", (GroupRequest r, BeaconDb db, HttpContext http) => SaveGroup(null, r, db, http)).ForAllDevices();
        operators.MapPut("/groups/{id:guid}", (Guid id, GroupRequest r, BeaconDb db, HttpContext http) => SaveGroup(id, r, db, http)).ForAllDevices();
        operators.MapDelete("/groups/{id:guid}", DeleteGroup).ForAllDevices();
        operators.MapPost("/targets/preview", Preview);
        operators.MapGet("/scripts", ListScripts);
        admin.MapPost("/scripts", (ScriptRequest r, BeaconDb db, HttpContext http) => SaveScript(null, r, db, http));
        admin.MapPut("/scripts/{id:guid}", (Guid id, ScriptRequest r, BeaconDb db, HttpContext http) => SaveScript(id, r, db, http));
        admin.MapDelete("/scripts/{id:guid}", DeleteScript);
        operators.MapPost("/jobs", Start);
        operators.MapPost("/jobs/{id:guid}/cancel", Cancel);
        api.MapGet("/jobs", ListJobs);
        api.MapGet("/jobs/{id:guid}", GetJob);
        api.MapGet("/jobs/{id:guid}/answers", Answers);
        api.MapGet("/jobs/{id:guid}/devices", JobDevices);
        api.MapGet("/jobs/{id:guid}/devices/{deviceId:guid}", JobDeviceDetail);
        api.MapGet("/devices/{id:guid}/jobs", DeviceJobs);
    }

    private static bool CanOperate(HttpContext http) => http.User.IsInRole(nameof(UserRole.Operator)) || http.User.IsInRole(nameof(UserRole.Administrator));

    // ---- Groups ----

    private static async Task<IResult> ListGroups(BeaconDb db)
    {
        var active = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        var result = new List<object>();
        foreach (var g in await db.Groups.AsNoTracking().OrderBy(g => g.Name.ToLower()).ToListAsync())
            result.Add(new { g.Id, g.Name, g.Description, deviceIds = db.Limited ? g.DeviceIds.Intersect(db.Scope) : g.DeviceIds, rules = Targeting.Rules(g), g.UpdatedAt, g.UpdatedBy, count = await Targeting.InGroup(db, active, g).CountAsync() });
        return Results.Ok(result);
    }

    private static async Task<IResult> SaveGroup(Guid? id, GroupRequest request, BeaconDb db, HttpContext http)
    {
        if (AgentApi.Clean(request.Name, 100) is not { } name) return AdminApi.Problem("Enter a name.");
        if ((request.Rules is null) == (request.DeviceIds is null)) return AdminApi.Problem("Choose either rules or devices.");
        if (request.Rules is not null && Targeting.Check(request.Rules) is { } problem) return AdminApi.Problem(problem);
        if (request.DeviceIds is { Count: 0 or > 10_000 }) return AdminApi.Problem("Choose between 1 and 10,000 devices.");
        if (await db.Groups.AnyAsync(g => g.Id != id && g.Name.ToLower() == name.ToLower())) return AdminApi.Problem("Another group has this name.", 409);
        var group = id is null ? null : await db.Groups.FindAsync(id);
        if (id is not null && group is null) return Results.NotFound();
        if (group is null) db.Groups.Add(group = new DeviceGroup { Name = name });
        group.Name = name;
        group.Description = AgentApi.Clean(request.Description, 300);
        group.DeviceIds = [.. (request.DeviceIds ?? []).Distinct()];
        group.RulesJson = request.Rules is null ? null
            : JsonSerializer.Serialize(request.Rules.Select(r => r with { Value = AgentApi.Clean(r.Value, 200) ?? "" }));
        (group.UpdatedAt, group.UpdatedBy) = (DateTimeOffset.UtcNow, http.Actor());
        db.AddAudit(http.Actor(), id is null ? "group.created" : "group.updated", name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.Ok(new { group.Id });
    }

    private static async Task<IResult> DeleteGroup(Guid id, BeaconDb db, HttpContext http)
    {
        if (await db.Groups.FindAsync(id) is not { } group) return Results.NotFound();
        if (await db.Users.Where(u => u.ScopeGroupIds != null && u.ScopeGroupIds.Contains(id)).Select(u => u.Username).FirstOrDefaultAsync() is { } user)
            return AdminApi.Problem($"{user} is limited to this group. Change that first.", 409);
        if (await db.Settings.AnyAsync(s => s.AgentPilotGroupId == id)) return AdminApi.Problem("New agents are tested on this group first. Change that in Settings.", 409);
        // Its devices would fall into the next ring that matches, with other rules for restarts.
        if ((await db.Rings.AsNoTracking().ToListAsync()).Find(r => JsonSerializer.Deserialize<TargetSpec>(r.TargetJson)?.GroupId == id) is { } ring)
            return AdminApi.Problem($"The patch ring {ring.Name} is for this group. Change or delete the ring first.", 409);
        db.Groups.Remove(group);
        db.AddAudit(http.Actor(), "group.deleted", group.Name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Preview(PreviewRequest request, BeaconDb db, ServerOptions options)
    {
        var (devices, text, problem) = await Targeting.ResolveAsync(db, request.Target, request.Portal ? DevicePlatform.Windows : request.Software ? request.Platform ?? DevicePlatform.Windows : request.Platform);
        if (problem is not null) return AdminApi.Problem(problem);
        var cutoff = DateTimeOffset.UtcNow - options.OnlineWindow;
        var found = await devices!.OrderBy(d => d.Hostname).Select(d => new { d.Id, d.Hostname, d.AgentVersion, d.Platform, online = d.LastSeenAt > cutoff }).ToListAsync();
        return Results.Ok(new
        {
            text, count = found.Count, online = found.Count(d => d.online), outdated = found.Count(d => request.Portal ? !JobService.AgentIs(d.AgentVersion, JobService.PortalAgent)
                : request.Patches || request.Software ? !JobService.Supports(d.AgentVersion, request.Patches ? JobKind.Patching : JobKind.Deployment, d.Platform) : !JobService.AgentIs(d.AgentVersion, MinimumAgent)),
            sample = found.Take(10).Select(d => d.Hostname),
            // Lets the console show the names behind a list of ids.
            devices = request.Target.DeviceIds is null ? null : found.Select(d => new { d.Id, d.Hostname }),
        });
    }

    // ---- Scripts ----

    private static async Task<IResult> ListScripts(BeaconDb db, JobKind kind)
    {
        var saved = await db.Scripts.AsNoTracking().Where(s => s.Kind == kind).ToListAsync();
        return Results.Ok(BuiltIn.All.Where(b => b.Kind == kind)
            .Select(b => new { id = b.Key, builtIn = true, b.Platform, b.Name, b.Description, b.Body, b.TimeoutSeconds, updatedAt = (DateTimeOffset?)null, updatedBy = (string?)null })
            .Concat(saved.Select(s => new { id = s.Id.ToString(), builtIn = false, s.Platform, s.Name, s.Description, s.Body, s.TimeoutSeconds, updatedAt = (DateTimeOffset?)s.UpdatedAt, updatedBy = (string?)s.UpdatedBy }))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase));
    }

    private static async Task<IResult> SaveScript(Guid? id, ScriptRequest request, BeaconDb db, HttpContext http)
    {
        if (request.Kind is not (JobKind.Question or JobKind.Action)) return AdminApi.Problem("Unknown kind.");
        if (!Enum.IsDefined(request.Platform)) return AdminApi.Problem("Unknown system.");
        if (AgentApi.Clean(request.Name, 100) is not { } name) return AdminApi.Problem("Enter a name.");
        if (CheckScript(request.Kind, request.Body, request.TimeoutSeconds) is { } problem) return AdminApi.Problem(problem);
        if (BuiltIn.All.Any(b => b.Kind == request.Kind && b.Platform == request.Platform && b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            || await db.Scripts.AnyAsync(s => s.Id != id && s.Kind == request.Kind && s.Platform == request.Platform && s.Name.ToLower() == name.ToLower()))
            return AdminApi.Problem("This name is already in use.", 409);
        var script = id is null ? null : await db.Scripts.FindAsync(id);
        if (id is not null && script is null) return Results.NotFound();
        if (script is null) db.Scripts.Add(script = new SavedScript { Kind = request.Kind, Platform = request.Platform, Name = name, Body = "" });
        if (script.Kind != request.Kind || script.Platform != request.Platform) return AdminApi.Problem("The kind and system of a script cannot change.", 409);
        (script.Name, script.Description, script.Body, script.TimeoutSeconds) = (name, AgentApi.Clean(request.Description, 300) ?? "", Normal(request.Body, request.Platform), request.TimeoutSeconds);
        (script.UpdatedAt, script.UpdatedBy) = (DateTimeOffset.UtcNow, http.Actor());
        db.AddAudit(http.Actor(), id is null ? "script.created" : "script.updated", name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.Ok(new { script.Id });
    }

    private static async Task<IResult> DeleteScript(Guid id, BeaconDb db, HttpContext http)
    {
        if (await db.Scripts.FindAsync(id) is not { } script) return Results.NotFound();
        db.Scripts.Remove(script);
        db.AddAudit(http.Actor(), "script.deleted", script.Name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static string? CheckScript(JobKind kind, string? body, int timeout) =>
        string.IsNullOrWhiteSpace(body) ? "Enter a script."
        : body.Length > MaxScript ? "The script is longer than 100,000 characters."
        : kind == JobKind.Question && timeout is < 5 or > 300 ? "A sensor's time limit must be between 5 and 300 seconds."
        : timeout is < 5 or > 14_400 ? "The time limit must be between 5 seconds and 4 hours." : null;

    private static string Normal(string body, DevicePlatform platform) => body.Replace("\0", "").ReplaceLineEndings(platform == DevicePlatform.Linux ? "\n" : "\r\n");

    // ---- Starting and stopping ----

    private static async Task<IResult> Start(StartRequest request, BeaconDb db, JobService jobs, HttpContext http)
    {
        if (request.Kind is not (JobKind.Question or JobKind.Action)) return AdminApi.Problem("Unknown kind.");
        if (!Enum.IsDefined(request.Platform)) return AdminApi.Problem("Unknown system.");
        string name, body;
        int timeout;
        var platform = request.Platform;
        if (request.ScriptId is { } scriptId)
        {
            if (await db.Scripts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == scriptId && s.Kind == request.Kind) is not { } saved)
                return AdminApi.Problem("That script no longer exists.", 404);
            (name, body, timeout, platform) = (saved.Name, saved.Body, saved.TimeoutSeconds, saved.Platform);
        }
        else if (request.BuiltIn is { } key)
        {
            if (BuiltIn.All.FirstOrDefault(b => b.Key == key && b.Kind == request.Kind) is not { } builtIn) return AdminApi.Problem("That script no longer exists.", 404);
            (name, body, timeout, platform) = (builtIn.Name, builtIn.Body, builtIn.TimeoutSeconds, builtIn.Platform);
        }
        else
        {
            if (!http.User.IsInRole(nameof(UserRole.Administrator))) return AdminApi.Problem("Only administrators can run a script that is not saved.", 403);
            (name, body, timeout) = (AgentApi.Clean(request.Name, 100) ?? "Typed script", request.Script ?? "", request.TimeoutSeconds ?? 600);
        }
        if (CheckScript(request.Kind, body, timeout) is { } scriptProblem) return AdminApi.Problem(scriptProblem);
        if (request.ExpiresMinutes is < 5 or > 30 * 24 * 60) return AdminApi.Problem("Devices can be given between 5 minutes and 30 days.");
        if (request.MaxConcurrent is < 1 or > 10_000 || request.StopAfterFailures is < 1 or > 10_000) return AdminApi.Problem("Limits must be between 1 and 10,000.");

        var (found, text, problem) = await Targeting.ResolveAsync(db, request.Target, platform);
        if (problem is not null) return AdminApi.Problem(problem);
        var devices = (await found!.Select(d => new { d.Id, d.Hostname }).ToListAsync()).Select(d => (d.Id, d.Hostname)).ToList();
        if (devices.Count == 0) return AdminApi.Problem($"No active {platform} devices match.", 409);
        if (devices.Count != request.ExpectedDevices)
            return AdminApi.Problem($"The selection now matches {devices.Count:N0} devices instead of {request.ExpectedDevices:N0}. Check it and confirm again.", 409);

        var now = DateTimeOffset.UtcNow;
        var question = request.Kind == JobKind.Question;
        var job = new Job
        {
            Kind = request.Kind, Platform = platform, Name = name, Script = Normal(body, platform), TimeoutSeconds = timeout, TargetText = text, CreatedAt = now, CreatedBy = http.Actor(),
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(request.ExpiresMinutes).ToUnixTimeSeconds()),
            MaxConcurrent = question ? null : request.MaxConcurrent, StopAfterFailures = question ? null : request.StopAfterFailures, SignerPem = "",
        };
        db.AddAudit(http.Actor(), question ? "question.asked" : "action.started", name, $"{devices.Count:N0} {(devices.Count == 1 ? "device" : "devices")}. {text}", http.ClientIp());
        // A question can hold any script, and it runs with full rights. Only the ones that come with the server are known to change nothing.
        await jobs.CreateAsync(db, job, devices, http.RequestAborted, approval: !question || request.ScriptId is not null || request.BuiltIn is null);
        return Results.Ok(new { job.Id });
    }

    private static async Task<IResult> Cancel(Guid id, BeaconDb db, JobService jobs, HttpContext http, bool running = false)
    {
        if (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id) is not { } job) return Results.NotFound();
        // Someone who may only see part of a job must not stop the rest.
        if (db.Limited && (job.TargetJson is not null || await db.JobDevices.IgnoreQueryFilters().AnyAsync(t => t.JobId == id && !db.Scope.Contains(t.DeviceId))))
            return AdminApi.Problem("This also covers devices that your account may not manage.", 403);
        var ended = await jobs.EndAsync(db, job, http.Actor(), $"Cancelled by {http.Actor()}", job.Kind switch { JobKind.Question => "question.cancelled", JobKind.Action => "action.cancelled", JobKind.Patching => "patching.cancelled", _ => "deployment.cancelled" }, http.ClientIp());
        // Also possible later, when someone first let the running scripts continue.
        if (running) ended |= await jobs.StopRunningAsync(db, job, http.Actor(), http.ClientIp()) > 0;
        return ended ? Results.NoContent() : AdminApi.Problem("It has already ended.", 409);
    }

    // ---- Reading ----

    private static async Task<IResult> ListJobs(BeaconDb db, JobKind kind, Guid? packageId, int page = 1)
    {
        const int size = 25;
        var query = db.Jobs.AsNoTracking().Where(j => j.Kind == kind && (packageId == null || j.PackageId == packageId));
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(j => j.CreatedAt).ThenBy(j => j.Id).Skip((Math.Clamp(page, 1, 100_000) - 1) * size).Take(size)
            .Select(j => new { j.Id, j.Name, j.TargetText, j.CreatedAt, j.CreatedBy, j.StartsAt, j.ExpiresAt, j.EndedAt, j.EndReason, j.AwaitingApproval, ongoing = j.TargetJson != null }).ToListAsync();
        var ids = items.Select(i => i.Id).ToList();
        var counts = (await db.JobDevices.Where(t => ids.Contains(t.JobId)).GroupBy(t => new { t.JobId, t.Status })
            .Select(g => new { g.Key.JobId, g.Key.Status, Count = g.Count() }).ToListAsync()).ToLookup(c => c.JobId);
        return Results.Ok(new
        {
            total, page, pageSize = size,
            items = items.Select(i => new { i.Id, i.Name, i.TargetText, i.CreatedAt, i.CreatedBy, i.StartsAt, i.ExpiresAt, i.EndedAt, i.EndReason, i.AwaitingApproval, i.ongoing, counts = counts[i.Id].ToDictionary(c => c.Status, c => c.Count) }),
        });
    }

    private static async Task<IResult> GetJob(Guid id, BeaconDb db, HttpContext http)
    {
        if (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id) is not { } j) return Results.NotFound();
        var counts = await db.JobDevices.Where(t => t.JobId == id).GroupBy(t => t.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        var software = j.Software is null ? null : SoftwareOrder.Parse(j.Software);
        var patches = j.Patches is null ? null : PatchOrder.Parse(j.Patches);
        var updates = patches is null ? null : await db.Updates.AsNoTracking().Where(u => patches.Updates.Contains(u.Id)).OrderBy(u => u.Title).Select(u => new { u.Id, u.Title }).ToListAsync();
        return Results.Ok(new
        {
            j.Id, j.Kind, j.Platform, j.Name, script = CanOperate(http) ? j.Script : null, j.TimeoutSeconds, j.TargetText, j.CreatedAt, j.CreatedBy, j.ExpiresAt,
            j.MaxConcurrent, j.StopAfterFailures, j.EndedAt, j.EndReason, j.AwaitingApproval, j.OpenMinutes, j.ApprovedBy, j.StopRequestedAt, counts,
            j.PackageId, j.StartsAt, ongoing = j.TargetJson != null, j.Retries, j.RetryMinutes,
            patches = patches is null ? null : new { patches.Restart, patches.NoticeMinutes, updates },
            // A command can contain a license key.
            software = software is null ? null : new { software.Uninstall, software.FileName, software.FileSize, command = CanOperate(http) ? software.Command : null },
        });
    }

    /// <summary>Counts how many devices gave each answer. A device that prints several lines gives several answers.</summary>
    private static async Task<IResult> Answers(Guid id, BeaconDb db)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == id && j.Kind == JobKind.Question)) return Results.NotFound();
        var rows = await db.JobDevices.AsNoTracking().Where(t => t.JobId == id && t.Status == JobDeviceStatus.Succeeded)
            .Select(t => new { t.DeviceId, t.Output }).ToListAsync();
        var answers = new Dictionary<string, List<Guid>>();
        foreach (var row in rows)
            foreach (var line in (row.Output ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).DefaultIfEmpty("(no answer)").Distinct())
                if (answers.TryGetValue(line, out var devices)) devices.Add(row.DeviceId);
                else answers[line] = [row.DeviceId];
        // A device list for every answer can be large, so rare answers beyond the first 2,000 are only counted.
        return Results.Ok(new
        {
            total = answers.Count,
            items = answers.OrderByDescending(a => a.Value.Count).ThenBy(a => a.Key, StringComparer.OrdinalIgnoreCase).Take(2000)
                .Select(a => new { answer = a.Key, count = a.Value.Count, deviceIds = a.Value }),
        });
    }

    private static async Task<IResult> JobDevices(Guid id, BeaconDb db, HttpContext http, JobDeviceStatus? status, string? search, int page = 1)
    {
        if (await db.Jobs.AsNoTracking().Where(j => j.Id == id).Select(j => (JobKind?)j.Kind).SingleOrDefaultAsync() is not { } kind) return Results.NotFound();
        const int size = 50;
        var query = db.JobDevices.AsNoTracking().Where(t => t.JobId == id && (status == null || t.Status == status));
        if (AdminApi.Like(search) is { } like) query = query.Where(t => EF.Functions.ILike(t.Hostname, like, "\\"));
        var show = kind == JobKind.Question || CanOperate(http);
        return Results.Ok(new
        {
            total = await query.CountAsync(), page, pageSize = size,
            // The ids of all matches, so that a new action can be aimed at them, for example at everything that failed.
            deviceIds = await query.Select(t => t.DeviceId).ToListAsync(),
            items = await query.OrderBy(t => t.Hostname).ThenBy(t => t.DeviceId).Skip((Math.Clamp(page, 1, 100_000) - 1) * size).Take(size)
                .Select(t => new { t.DeviceId, t.Hostname, t.Status, t.SentAt, t.FinishedAt, t.ExitCode, t.Error, t.Note, t.RestartNeeded, t.Attempt, t.NotBefore, t.DurationMs, output = show ? t.Output!.Substring(0, 300) : null }).ToListAsync(),
        });
    }

    private static async Task<IResult> JobDeviceDetail(Guid id, Guid deviceId, BeaconDb db, HttpContext http)
    {
        var question = await db.Jobs.AnyAsync(j => j.Id == id && j.Kind == JobKind.Question);
        if (!question && !CanOperate(http)) return Results.StatusCode(StatusCodes.Status403Forbidden); // A script may print anything it finds.
        return await db.JobDevices.AsNoTracking().Where(t => t.JobId == id && t.DeviceId == deviceId)
            .Select(t => new { t.DeviceId, t.Hostname, t.Status, t.SentAt, t.FinishedAt, t.ExitCode, t.Error, t.Note, t.RestartNeeded, t.DurationMs, t.Output, t.Truncated })
            .SingleOrDefaultAsync() is { } row ? Results.Ok(row) : Results.NotFound();
    }

    private static async Task<IResult> DeviceJobs(Guid id, BeaconDb db) => Results.Ok(await
        (from t in db.JobDevices.AsNoTracking()
         where t.DeviceId == id
         join j in db.Jobs on t.JobId equals j.Id
         where j.Kind != JobKind.Question
         orderby j.CreatedAt descending
         select new { jobId = j.Id, j.Kind, j.Name, j.CreatedAt, j.CreatedBy, t.Status, t.FinishedAt, t.ExitCode, t.Error, t.Note, t.RestartNeeded }).Take(100).ToListAsync());
}
