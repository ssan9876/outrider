using System.Linq.Expressions;
using System.Text.Json;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Jobs;

public enum RuleField { Name, Platform, OperatingSystem, Tag, Domain, Location, DirectoryGroup, IpAddress, Software, Model }
public enum RuleOperator { Is, IsNot, Contains, NotContains }
public sealed record GroupRule(RuleField Field, RuleOperator Operator, string Value);

/// <summary>Which devices a question or action is for. Exactly one part is set; "all" has to be said on purpose.</summary>
public sealed record TargetSpec(bool All = false, Guid? GroupId = null, List<Guid>? DeviceIds = null, List<GroupRule>? Rules = null);

public static class Targeting
{
    public static List<GroupRule>? Rules(DeviceGroup group) =>
        group.RulesJson is null ? null : JsonSerializer.Deserialize<List<GroupRule>>(group.RulesJson);

    /// <summary>Returns a message when the rules cannot be used. An empty list would silently mean every device.</summary>
    public static string? Check(List<GroupRule>? rules) =>
        rules is not { Count: > 0 and <= 20 } ? "Add between 1 and 20 rules."
        : rules.Any(r => !Enum.IsDefined(r.Field) || !Enum.IsDefined(r.Operator) || string.IsNullOrWhiteSpace(r.Value) || r.Value.Length > 200)
            ? "Every rule needs a value of up to 200 characters." : null;

    /// <summary>Active devices only: pending and revoked ones never receive work.</summary>
    /// <param name="platform">What the work is made for. Other devices are left out, even when they were chosen by name.</param>
    public static async Task<(IQueryable<Device>? Devices, string Text, string? Problem)> ResolveAsync(BeaconDb db, TargetSpec? target, DevicePlatform? platform)
    {
        var devices = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active && (platform == null || d.Platform == platform));
        if (target is null || (target.All ? 1 : 0) + (target.GroupId is null ? 0 : 1) + (target.DeviceIds is null ? 0 : 1) + (target.Rules is null ? 0 : 1) != 1)
            return (null, "", "Choose which devices this is for.");
        if (target.All) return (devices, db.Limited ? "All devices this account may manage" : "All devices", null);
        if (target.DeviceIds is { } ids)
            return ids.Count is 0 or > 10_000 ? (null, "", "Choose between 1 and 10,000 devices.")
                : (devices.Where(d => ids.Contains(d.Id)), ids.Count == 1 ? "1 chosen device" : $"{ids.Count:N0} chosen devices", null);
        if (target.Rules is { } rules)
            return Check(rules) is { } problem ? (null, "", problem) : (Apply(db, devices, rules), Describe(rules), null);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == target.GroupId);
        return group is null ? (null, "", "That group no longer exists.") : (InGroup(db, devices, group), $"Group: {group.Name}", null);
    }

    public static IQueryable<Device> InGroup(BeaconDb db, IQueryable<Device> devices, DeviceGroup group) =>
        Rules(group) is { } rules ? Apply(db, devices, rules) : devices.Where(d => group.DeviceIds.Contains(d.Id));

    private static string Describe(List<GroupRule> rules)
    {
        var text = string.Join(" and ", rules.Select(r => $"{r.Field switch
        {
            RuleField.OperatingSystem => "operating system", RuleField.Platform => "system", RuleField.IpAddress => "IP address", RuleField.DirectoryGroup => "AD group",
            RuleField.Location => "AD location", _ => r.Field.ToString().ToLowerInvariant(),
        }} {r.Operator switch
        {
            RuleOperator.Is => "is", RuleOperator.IsNot => "is not", RuleOperator.Contains => "contains", _ => "does not contain",
        }} \"{r.Value.Trim()}\""));
        text = char.ToUpperInvariant(text[0]) + text[1..];
        return text.Length > 300 ? text[..299] + "…" : text;
    }

    private static IQueryable<Device> Apply(BeaconDb db, IQueryable<Device> devices, List<GroupRule> rules)
    {
        foreach (var rule in rules)
        {
            var exact = rule.Operator is RuleOperator.Is or RuleOperator.IsNot;
            var any = AdminApi.Like(rule.Value)!;
            var match = Match(db, rule.Field, exact ? any[1..^1] : any, exact);
            if (rule.Operator is RuleOperator.IsNot or RuleOperator.NotContains)
                match = Expression.Lambda<Func<Device, bool>>(Expression.Not(match.Body), match.Parameters);
            devices = devices.Where(match);
        }
        return devices;
    }

    /// <summary>Missing values count as empty text, so "is not" also finds devices where the value is unknown.</summary>
    private static Expression<Func<Device, bool>> Match(BeaconDb db, RuleField field, string like, bool exact)
    {
        var below = like + "/%"; // An OU includes the OUs inside it.
        return field switch
        {
            RuleField.Name => d => EF.Functions.ILike(d.Hostname, like, "\\"),
            RuleField.OperatingSystem => d => EF.Functions.ILike(d.OsName ?? "", like, "\\"),
            RuleField.Platform => d => EF.Functions.ILike(d.Platform == DevicePlatform.Linux ? "Linux" : "Windows", like, "\\"),
            RuleField.Tag => d => d.Tags.Any(t => EF.Functions.ILike(t, like, "\\")),
            RuleField.Domain => d => EF.Functions.ILike(d.Domain ?? "", like, "\\"),
            RuleField.IpAddress => d => EF.Functions.ILike(d.LastIp ?? "", like, "\\"),
            RuleField.Model => d => EF.Functions.ILike(d.Model ?? "", like, "\\"),
            RuleField.Software => d => db.Software.Any(s => s.DeviceId == d.Id && EF.Functions.ILike(s.Name, like, "\\")),
            RuleField.Location => d => db.DirectoryComputers.Any(c => c.Name.ToLower() == d.Hostname.ToLower() && c.Domain == (d.Domain ?? "").ToLower()
                && (EF.Functions.ILike(c.Container, like, "\\") || (exact && EF.Functions.ILike(c.Container, below, "\\")))),
            _ => d => db.DirectoryComputers.Any(c => c.Name.ToLower() == d.Hostname.ToLower() && c.Domain == (d.Domain ?? "").ToLower()
                && c.Groups.Any(g => EF.Functions.ILike(g, like, "\\"))),
        };
    }
}
