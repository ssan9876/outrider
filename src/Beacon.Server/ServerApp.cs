using Beacon.Server.Patching;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Security;
using Beacon.Server.Software;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Beacon.Server;

public static class ServerApp
{
    /// <summary>The settings the installed service uses, for commands that run beside it.</summary>
    public static ServerOptions ReadOptions()
    {
        var environment = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(ServerOptions.ResolveDataDirectory(environment["Beacon:DataDirectory"]), "settings.json"), optional: true)
            .AddEnvironmentVariables().Build();
        var options = new ServerOptions();
        configuration.GetSection("Beacon").Bind(options);
        options.ApplyDefaults();
        return options;
    }

    public static string Version => typeof(ServerApp).Assembly.GetName().Version!.ToString(3);

    /// <summary>"beacon-server health [seconds]": waits until the server on this machine answers. The install scripts use it.</summary>
    public static async Task<int> CheckHealthAsync(string[] args)
    {
        var until = DateTime.UtcNow.AddSeconds(args.Length > 1 && int.TryParse(args[1], out var seconds) ? seconds : 0);
        // It asks this machine only, whose certificate is made for its public name.
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            { BaseAddress = new Uri($"https://127.0.0.1:{ReadOptions().ConsolePort}"), Timeout = TimeSpan.FromSeconds(10) };
        while (true)
        {
            string problem;
            try
            {
                using var response = await client.GetAsync("/api/health");
                // Older versions answer every path with the console's page.
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json") { Console.WriteLine("The server is running."); return 0; }
                problem = $"The server answered {(int)response.StatusCode}.";
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { problem = "The server does not answer."; }
            if (DateTime.UtcNow >= until) { Console.Error.WriteLine(problem); return 1; }
            await Task.Delay(1000);
        }
    }

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            // Services start in a system folder, so files are located relative to the program.
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Host.UseWindowsService(o => o.ServiceName = "BeaconServer").UseSystemd();

        // settings.json sits in the protected data directory, so it is the right place for the database password.
        var dataDirectory = ServerOptions.ResolveDataDirectory(builder.Configuration["Beacon:DataDirectory"]);
        builder.Configuration.AddJsonFile(Path.Combine(dataDirectory, "settings.json"), optional: true);
        builder.Configuration.AddEnvironmentVariables().AddCommandLine(args);
        var options = new ServerOptions();
        builder.Configuration.GetSection("Beacon").Bind(options);
        options.ApplyDefaults();
        ProtectedDirectory.Ensure(options.DataDirectory);
        var ca = new CertificateAuthority(options);

        builder.Services.AddSingleton(options).AddSingleton(ca).AddSingleton<SetupToken>();
        builder.Services.AddSingleton<DirectoryService>().AddHostedService(s => s.GetRequiredService<DirectoryService>());
        builder.Services.AddSingleton<WorkSignal>().AddSingleton<JobService>().AddHostedService(s => s.GetRequiredService<JobService>());
        builder.Services.AddSingleton<Agents.AgentRollout>().AddSingleton<Monitoring.Backups>();
        builder.Services.AddSingleton<Monitoring.AlertService>().AddHostedService(s => s.GetRequiredService<Monitoring.AlertService>());
        builder.Services.AddSingleton<PatchService>().AddHostedService(s => s.GetRequiredService<PatchService>());
        builder.Services.AddSingleton<Portal.PortalService>();
        builder.Services.AddSingleton<SoftwareFiles>().AddHostedService(s => s.GetRequiredService<SoftwareFiles>());
        // PostgreSQL allows 100 connections by default and so does Npgsql's pool, which leaves none spare when every
        // device checks in at once. With a smaller pool the extra requests queue for a moment instead of failing.
        var database = new NpgsqlConnectionStringBuilder(options.Database);
        if (!database.ShouldSerialize("Maximum Pool Size")) database.MaxPoolSize = 40;
        builder.Services.AddDbContext<BeaconDb>(o => o.UseNpgsql(database.ConnectionString));
        builder.Services.AddDataProtection().SetApplicationName("Beacon")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDirectory, "session-keys")));
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "__Host-beacon";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.Events.OnValidatePrincipal = AdminApi.ValidateSession;
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        builder.Services.AddAuthorizationBuilder()
            .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(AdminApi.HasFullAccess).Build())
            .AddPolicy(AdminApi.SessionPolicy, p => p.RequireAuthenticatedUser())
            .AddPolicy(AdminApi.OperatorPolicy, p => p.RequireRole(nameof(UserRole.Operator), nameof(UserRole.Administrator)).RequireAssertion(AdminApi.HasFullAccess))
            .AddPolicy(AdminApi.AdminPolicy, p => p.RequireRole(nameof(UserRole.Administrator)).RequireAssertion(AdminApi.HasFullAccess));

        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            void PerAddress(string policy, int perMinute) => o.AddPolicy(policy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.ClientIp() ?? "", _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
            PerAddress("login", 20);
            PerAddress("enroll", 30);
        });

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
            var custom = options.ConsoleCertificatePath.Length > 0
                ? X509CertificateLoader.LoadPkcs12FromFile(options.ConsoleCertificatePath, options.ConsoleCertificatePassword) : null;
            k.ListenAnyIP(options.ConsolePort, l => l.UseHttps(h => h.ServerCertificateSelector = (_, _) => custom ?? ca.ServerCertificate));
            k.ListenAnyIP(options.AgentPort, l => l.UseHttps(h =>
            {
                h.ServerCertificateSelector = (_, _) => ca.ServerCertificate;
                // Optional at the TLS layer only because a device has no certificate until it enrolls.
                h.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                h.ClientCertificateValidation = (cert, _, _) => ca.IsValidDeviceCertificate(cert);
            }));
        });

        var app = builder.Build();

        // The two ports are separate surfaces: a firewall rule for one must not expose the other.
        app.Use(async (http, next) =>
        {
            var agentPath = http.Request.Path.StartsWithSegments("/agent");
            if (agentPath != (http.Connection.LocalPort == options.AgentPort))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            if (http.Request.Path.StartsWithSegments("/api"))
            {
                headers.CacheControl = "no-store";
                // Browsers cannot send a custom header cross-site without permission, which blocks forged requests.
                if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey("X-Beacon"))
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
            }
            await next(http);
        });
        app.Use(AgentApi.Guard);
        app.UseStaticFiles();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        AgentApi.Map(app);
        AdminApi.Map(app);
        app.Map("/api/{**rest}", () => Results.NotFound());
        app.MapFallbackToFile("index.html");
        return app;
    }

    public static async Task PrepareAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
        await db.Database.MigrateAsync();
        if (await db.Users.AnyAsync()) return;
        var token = app.Services.GetRequiredService<SetupToken>();
        token.Create();
        app.Logger.LogWarning("First-time setup: open the console and enter the token stored in {Path}", token.FilePath);
    }
}
