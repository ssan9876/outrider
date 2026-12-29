using System.Text.Json;
using Beacon.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
        case ["version"]: Console.WriteLine(AgentWorker.Version); return 0;
        case ["inventory"]:
            Console.WriteLine(JsonSerializer.Serialize(InventoryCollector.Collect().Inventory, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        case ["updates"]:
            Console.WriteLine(JsonSerializer.Serialize(SystemUpdater.ScanNow(), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        case ["status"]: return Commands.Status(new AgentStore(data));
        case ["install", var file]: return Installation.Install(new AgentStore(data), file, image: false);
        case ["install", var file, "--image"]: return Installation.Install(new AgentStore(data), file, image: true);
        case ["register"]: Installation.Register(); return 0; // Used by the installation and after an update.
        case ["uninstall"]: Installation.Uninstall(new AgentStore(data)); return 0;
        case ["configure", var file]: return Commands.Configure(new AgentStore(data), file, image: false);
        case ["configure", var file, "--image"]: return Commands.Configure(new AgentStore(data), file, image: true);
        case ["unseal"]: return Commands.Unseal(new AgentStore(data));
        case ["reset"]:
            new AgentStore(data).Reset();
            Console.WriteLine("This device's identity was removed. Enrolling again needs a new package or agent-config.json.");
            return 0;
        case ["apply-update"]: return await SelfUpdater.ApplyAsync(new AgentStore(data)); // Started by the service, from a copy of this program.
        default:
            Console.Error.WriteLine("Commands: status | inventory | updates | version | install <agent-config.json> [--image] | uninstall | configure <agent-config.json> [--image] | unseal | reset");
            return 87;
    }
}
catch (Exception e)
{
    Console.Error.WriteLine(e is UnauthorizedAccessException ? "Access denied. Run this as root." : e.Message);
    return e is UnauthorizedAccessException ? 5 : 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddSystemd();
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Services.AddSingleton(new AgentStore(data));
builder.Services.AddHostedService<AgentWorker>();
await builder.Build().RunAsync();
return 0;
