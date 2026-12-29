using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Beacon.Tests;

/// <summary>Runs the real server on spare ports with its own temporary database. Needs BEACON_TEST_DB.</summary>
public class ServerFixture : IAsyncLifetime
{
    public const string AdminPassword = "correct horse battery";
    /// <summary>Off for most tests, so that they can sign in in one step.</summary>
    protected virtual bool RequireMfa => false;
    private readonly string _admin = Environment.GetEnvironmentVariable("BEACON_TEST_DB")
        ?? throw new InvalidOperationException("Set BEACON_TEST_DB to a PostgreSQL connection string whose user can create databases.");
    private readonly string _name = $"beacon_test_{Guid.NewGuid():N}";
    private readonly string _directory = Directory.CreateTempSubdirectory("beacon-test").FullName;
    private WebApplication _app = null!;

    public IServiceProvider Services => _app.Services;
    public int ConsolePort { get; } = FreePort();
    public int AgentPort { get; } = FreePort();
    public HttpClient Admin { get; private set; } = null!;
    public HttpStatusCode WrongTokenResult { get; private set; }

    public async Task InitializeAsync()
    {
        await Sql($"CREATE DATABASE {_name}");
        var database = new NpgsqlConnectionStringBuilder(_admin) { Database = _name }.ConnectionString;
        _app = ServerApp.Build([$"--Beacon:Database={database}", $"--Beacon:DataDirectory={_directory}", "--Beacon:PublicHost=localhost",
            $"--Beacon:ConsolePort={ConsolePort}", $"--Beacon:AgentPort={AgentPort}", $"--Beacon:RequireMfa={RequireMfa}"]);
        await ServerApp.PrepareAsync(_app);
        await _app.StartAsync();

        Admin = Browser();
        var token = await File.ReadAllTextAsync(Path.Combine(_directory, "setup-token.txt"));
        WrongTokenResult = (await Admin.PostAsJsonAsync("/api/setup", new { token = "wrong", username = "admin", password = AdminPassword })).StatusCode;
        (await Admin.PostAsJsonAsync("/api/setup", new { token, username = "admin", password = AdminPassword })).EnsureSuccessStatusCode();
    }

    /// <summary>A separate browser session with its own cookies.</summary>
    public HttpClient Browser(bool sendHeader = true)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        }) { BaseAddress = new Uri($"https://localhost:{ConsolePort}") };
        if (sendHeader) client.DefaultRequestHeaders.Add("X-Beacon", "1");
        return client;
    }

    public async Task<AgentConfig> CreateKey(int maxUses = 1, bool requireApproval = false, bool approveFromDirectory = false)
    {
        var response = await Admin.PostAsJsonAsync("/api/enrollment-keys",
            new { name = $"test {Guid.NewGuid():N}", maxUses, validDays = 1, requireApproval, approveFromDirectory, tags = new[] { "lab" } });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentConfig>())!;
    }

    public static async Task<TestDevice> Enroll(AgentConfig config, string hostname)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new ServerClient(config.ServerUrl, config.ServerCaPem, null);
        var response = await client.PostAsync<EnrollRequest, EnrollResponse>("/agent/enroll",
            new EnrollRequest(config.EnrollmentKey!, TestDevice.Csr(key), hostname, Guid.NewGuid().ToString(), "Windows 11 Pro", "0.1.0"), default);
        return new TestDevice(config, response.DeviceId, TestDevice.Bind(response.CertificatePem, key));
    }

    private static readonly HashSet<int> Taken = [];

    /// <summary>Below the range that outgoing connections use, because one of them could take the port before the server does.</summary>
    private static int FreePort()
    {
        while (true)
        {
            var port = Random.Shared.Next(20000, 32000);
            lock (Taken) if (!Taken.Add(port)) continue;
            try
            {
                using var listener = new TcpListener(IPAddress.IPv6Any, port);
                listener.Start();
                return port;
            }
            catch (SocketException) { }
        }
    }

    private async Task Sql(string sql)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await Sql($"DROP DATABASE {_name} WITH (FORCE)");
        Directory.Delete(_directory, true);
    }
}

public sealed class TestDevice(AgentConfig config, Guid id, X509Certificate2 certificate)
{
    public Guid Id => id;
    public AgentConfig Config => config;
    public string CertificatePem => certificate.ExportCertificatePem();
    public ServerClient Client { get; } = new(config.ServerUrl, config.ServerCaPem, certificate);

    public Task<CheckInResponse> CheckIn(string hostname = "PC", string? hash = null, string? domain = null) =>
        Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(hostname, "0.1.0", DateTimeOffset.Now, "LAB\\sam", hash, domain), default);

    public static string Csr(ECDsa key) => new CertificateRequest("CN=ignored", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

    public static X509Certificate2 Bind(string pem, ECDsa key)
    {
        using var cert = X509Certificate2.CreateFromPem(pem);
        using var withKey = cert.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}
