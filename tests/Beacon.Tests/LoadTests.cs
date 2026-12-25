using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Beacon.Contracts;
using Xunit.Abstractions;

namespace Beacon.Tests;

/// <summary>Simulates 1,000 devices, each with its own address and certificate. Every check-in opens a new TLS connection,
/// because real agents are quiet for a minute between check-ins and rarely keep one open.</summary>
[Trait("Category", "Load")]
public sealed class LoadTests(ServerFixture server, ITestOutputHelper output) : IClassFixture<ServerFixture>
{
    private const int Devices = 1000;

    [Fact]
    public async Task Thousand_devices()
    {
        var config = await server.CreateKey(Devices);
        var devices = new HttpClient[Devices];
        await Measure("Enroll, 50 at a time", Devices, 50, async i =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var anonymous = Client(i, null);
            using var response = await anonymous.PostAsJsonAsync("/agent/enroll", new EnrollRequest(
                config.EnrollmentKey!, TestDevice.Csr(key), $"PC-{i:0000}", Guid.NewGuid().ToString(), "Windows 11 Pro", "0.1.0"));
            response.EnsureSuccessStatusCode();
            devices[i] = Client(i, TestDevice.Bind((await response.Content.ReadFromJsonAsync<EnrollResponse>())!.CertificatePem, key));
        });
        var software = Enumerable.Range(0, 150).Select(n => new SoftwareInfo($"Program {n}", $"{n}.0", "Example Ltd", "20260101")).ToList();
        await Measure("First inventory, 150 programs each, 50 at a time", Devices, 50, async i =>
        {
            using var response = await devices[i].PostAsJsonAsync("/agent/inventory", new InventoryReport
            {
                Hash = "h", Inventory = new Inventory { OsName = "Windows 11 Pro", Disks = [new("C:", null, "NTFS", 500, 200)], Software = software },
            });
            response.EnsureSuccessStatusCode();
        });

        // The worst case: every agent arrives in the same instant.
        var burst = Measure("Check-in, all at once", Devices, Devices, i => CheckIn(devices[i]));
        var dashboard = Stopwatch.StartNew();
        (await server.Admin.GetAsync("/api/dashboard")).EnsureSuccessStatusCode();
        output.WriteLine($"Dashboard during the burst: {dashboard.ElapsedMilliseconds} ms");
        Assert.True(await burst < TimeSpan.FromSeconds(30), "The burst should clear well within one check-in interval.");

        // Normal running: 1,000 devices spread over a minute is about 17 per second.
        var steady = new List<Task<double>>();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 340; i++)
        {
            var due = TimeSpan.FromSeconds(i / 17.0) - clock.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due);
            steady.Add(Timed(() => CheckIn(devices[i])));
        }
        Report("Check-in at 17 per second", await Task.WhenAll(steady), clock.Elapsed);

        var list = Stopwatch.StartNew();
        (await server.Admin.GetAsync("/api/devices?search=PC-05")).EnsureSuccessStatusCode();
        output.WriteLine($"Device search: {list.ElapsedMilliseconds} ms");
        foreach (var device in devices) device.Dispose();
    }

    private static async Task CheckIn(HttpClient device)
    {
        using var response = await device.PostAsJsonAsync("/agent/checkin", new CheckInRequest("PC", "0.1.0", DateTimeOffset.UtcNow, "LAB\\sam", "h"));
        response.EnsureSuccessStatusCode();
        Assert.False((await response.Content.ReadFromJsonAsync<CheckInResponse>())!.SendInventory);
    }

    private HttpClient Client(int index, X509Certificate2? certificate)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            // Linux accepts any 127.x address, which gives each device its own, as on a real network.
            ConnectCallback = async (_, cancel) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                socket.Bind(new IPEndPoint(new IPAddress([127, 1, (byte)(index / 250), (byte)(index % 250 + 1)]), 0));
                await socket.ConnectAsync(IPAddress.Loopback, server.AgentPort, cancel);
                return new NetworkStream(socket, true);
            },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (certificate is not null) handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate;
        return new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{server.AgentPort}"), Timeout = TimeSpan.FromSeconds(60) };
    }

    private async Task<TimeSpan> Measure(string name, int count, int parallel, Func<int, Task> action)
    {
        var clock = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(parallel);
        var times = await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
        {
            await gate.WaitAsync();
            try { return await Timed(() => action(i)); }
            finally { gate.Release(); }
        }));
        Report(name, times, clock.Elapsed);
        return clock.Elapsed;
    }

    private static async Task<double> Timed(Func<Task> action)
    {
        var clock = Stopwatch.StartNew();
        await action();
        return clock.Elapsed.TotalMilliseconds;
    }

    private void Report(string name, double[] times, TimeSpan total)
    {
        Array.Sort(times);
        output.WriteLine($"{name}: {times.Length} in {total.TotalSeconds:0.0} s, median {times[times.Length / 2]:0} ms, 95% under {times[times.Length * 95 / 100]:0} ms, slowest {times[^1]:0} ms");
    }
}
