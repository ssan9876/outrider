using Beacon.Server;

if (args is ["reset-mfa", ..]) return await Beacon.Server.Api.MfaApi.ResetFromServer(args);

var app = ServerApp.Build(args);
await ServerApp.PrepareAsync(app);
await app.RunAsync();
return 0;
