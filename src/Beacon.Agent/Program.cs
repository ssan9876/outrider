using System.Text.Json;
using Beacon.Agent;
using Beacon.Agent.Portal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

var arguments = args.ToList();
var data = AgentStore.DefaultDirectory;
var index = arguments.IndexOf("--data-dir");
if (index >= 0 && index + 1 < arguments.Count)
{
    data = Path.GetFullPath(arguments[index + 1]);
    arguments.RemoveRange(index, 2);
}

try
{
    switch (arguments)
    {
        case []: break;
        case ["inventory"]:
            Console.WriteLine(JsonSerializer.Serialize(InventoryCollector.Collect().Inventory, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        case ["updates"]:
            Console.WriteLine(JsonSerializer.Serialize(WindowsUpdater.ScanNow(), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        case ["portal"]: return await PortalWindow.RunAsync(open: true); // The Start menu entry.
        case ["portal", "--no-browser"]: return await PortalWindow.RunAsync(open: false);
        case ["status"]: return Commands.Status(new AgentStore(data));
        case ["configure", var file]: return Commands.Configure(new AgentStore(data), file, image: false);
        case ["configure", var file, "--image"]: return Commands.Configure(new AgentStore(data), file, image: true);
        case ["unseal"]: return Commands.Unseal(new AgentStore(data));
        case ["reset"]:
            new AgentStore(data).Reset();
            Console.WriteLine("This device's identity was removed. Enrolling again needs a new package or agent-config.json.");
            return 0;
        case ["apply-update"]: return await SelfUpdater.ApplyAsync(new AgentStore(data)); // Started by the service, from a copy of this program.
        case ["remove"]: // Used by the uninstaller.
            new AgentStore(data).RemoveAll();
            return 0;
        default:
            Console.Error.WriteLine("Commands: status | inventory | updates | portal | configure <agent-config.json> [--image] | unseal | reset | remove");
            return 87;
    }
}
catch (Exception e)
{
    Console.Error.WriteLine(e is UnauthorizedAccessException ? "Access denied. Run this as administrator." : e.Message);
    return e is UnauthorizedAccessException ? 5 : 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = Commands.ServiceName);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
// The event log records only warnings by default, but enrollment and image mode are worth seeing there too.
builder.Logging.AddFilter<EventLogLoggerProvider>("Beacon", LogLevel.Information);
builder.Services.AddSingleton(new AgentStore(data));
builder.Services.AddHostedService<AgentWorker>();
await builder.Build().RunAsync();
return 0;
