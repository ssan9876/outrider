using Beacon.Server;

if (args is ["reset-mfa", ..]) return await Beacon.Server.Api.MfaApi.ResetFromServer(args);

if (args is ["backup" or "restore", ..]) return await Beacon.Server.Monitoring.Backups.CommandAsync(args);

if (args is ["version"]) { Console.WriteLine(ServerApp.Version); return 0; }

if (args is ["health", ..]) return await ServerApp.CheckHealthAsync(args);

var app = ServerApp.Build(args);
await ServerApp.PrepareAsync(app);
await app.RunAsync();
return 0;
