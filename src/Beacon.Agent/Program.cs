using System.Text.Json;
using Beacon.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beacon", "Agent");
var index = Array.IndexOf(args, "--data-dir");
if (index >= 0 && index + 1 < args.Length) data = Path.GetFullPath(args[index + 1]);

switch (args.FirstOrDefault())
{
    case "inventory":
        Console.WriteLine(JsonSerializer.Serialize(InventoryCollector.Collect().Inventory, new JsonSerializerOptions { WriteIndented = true }));
        return;
    case "reset":
        new AgentStore(data).Reset();
        Console.WriteLine("This device's identity was removed. Enrolling again needs a new agent-config.json.");
        return;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "BeaconAgent");
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Services.AddSingleton(new AgentStore(data));
builder.Services.AddHostedService<AgentWorker>();
await builder.Build().RunAsync();
