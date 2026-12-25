using System.Reflection;
using Beacon.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

public sealed class AgentWorker(AgentStore store, ILogger<AgentWorker> log) : BackgroundService
{
    private static readonly TimeSpan InventoryAge = TimeSpan.FromHours(4);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(120);
    public static readonly string Version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    private ServerClient? _client;
    private DateTime _certificateExpires;
    private InventoryReport? _inventory;
    private DateTimeOffset _inventoryAt;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = TimeSpan.FromSeconds((await RunOnceAsync(stop)).IntervalSeconds);
                failures = 0;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // Management must survive any single failure, so every error becomes a slower retry.
                failures++;
                delay = e is RejectedException ? MaxBackoff
                    : TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, 15 * Math.Pow(2, Math.Min(failures, 10) - 1)));
                log.LogWarning("Check-in failed: {Message} Retrying in about {Delay}.", (e.InnerException ?? e).Message, delay);
                ResetClient();
            }
            // Jitter keeps many devices from arriving together, for example after a server restart.
            await Task.Delay(delay * (0.9 + Random.Shared.NextDouble() * 0.2), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Enrolls if needed, checks in, and sends inventory when the server asks.</summary>
    public async Task<CheckInResponse> RunOnceAsync(CancellationToken cancel)
    {
        var config = store.LoadConfig() ?? throw new InvalidOperationException("agent-config.json was not found in the agent's data folder.");
        if (store.LoadState() is null) await EnrollAsync(config, cancel);
        if (config.EnrollmentKey is not null) store.SaveConfig(config with { EnrollmentKey = null });
        var client = _client ??= Connect(config);
        if (_certificateExpires - DateTime.Now < RenewBefore)
        {
            await RenewAsync(client, cancel);
            ResetClient();
            client = _client = Connect(config);
        }

        if (_inventory is null || DateTimeOffset.UtcNow - _inventoryAt > InventoryAge)
        {
            _inventory = InventoryCollector.Collect();
            _inventoryAt = DateTimeOffset.UtcNow;
        }
        var response = await client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(
            Environment.MachineName, Version, DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64),
            InventoryCollector.LoggedOnUser(), _inventory.Hash), cancel);
        if (response.SendInventory)
        {
            await client.PostAsync("/agent/inventory", _inventory, cancel);
            log.LogInformation("Inventory sent ({Count} programs).", _inventory.Inventory.Software.Count);
        }
        return response with { IntervalSeconds = Math.Clamp(response.IntervalSeconds, 5, 3600) };
    }

    private async Task EnrollAsync(AgentConfig config, CancellationToken cancel)
    {
        if (config.EnrollmentKey is null) throw new RejectedException("This device is not enrolled and has no enrollment key.");
        using var client = new ServerClient(config.ServerUrl, config.ServerCaPem, null);
        using var key = store.CreateKey();
        try
        {
            var response = await client.PostAsync<EnrollRequest, EnrollResponse>("/agent/enroll", new EnrollRequest(
                config.EnrollmentKey, AgentStore.CreateRequest(key), Environment.MachineName, InventoryCollector.HardwareId(),
                InventoryCollector.OsName(), Version), cancel);
            store.SaveState(new AgentState(response.DeviceId, store.Install(response.CertificatePem, key)));
            log.LogInformation("Enrolled as device {DeviceId}.", response.DeviceId);
        }
        catch
        {
            key.Delete();
            throw;
        }
    }

    public async Task RenewAsync(ServerClient client, CancellationToken cancel)
    {
        var state = store.LoadState()!;
        using var key = store.CreateKey();
        try
        {
            var response = await client.PostAsync<RenewRequest, RenewResponse>("/agent/renew", new RenewRequest(AgentStore.CreateRequest(key)), cancel);
            store.SaveState(state with { CertThumbprint = store.Install(response.CertificatePem, key) });
        }
        catch
        {
            key.Delete();
            throw;
        }
        store.RemoveCertificate(state.CertThumbprint);
        log.LogInformation("Device certificate renewed.");
    }

    public ServerClient Connect(AgentConfig config)
    {
        var state = store.LoadState()!;
        var cert = store.FindCertificate(state.CertThumbprint)
            ?? throw new RejectedException("The device certificate is missing. Run 'beacon-agent reset' and enroll again.");
        _certificateExpires = cert.NotAfter;
        return new ServerClient(config.ServerUrl, config.ServerCaPem, cert);
    }

    private void ResetClient()
    {
        _client?.Dispose();
        _client = null;
    }

    public override void Dispose()
    {
        ResetClient();
        base.Dispose();
    }
}
