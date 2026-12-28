using System.Reflection;
using Beacon.Agent.Portal;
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
    private volatile bool _inventoryStale;
    private Task _jobs = Task.CompletedTask;
    private Task _scans = Task.CompletedTask;
    private Task _portal = Task.CompletedTask;
    private readonly WindowsUpdater _updater = new(store, log);
    private readonly SelfUpdater _self = new(store, log);
    private volatile JobRunner? _runner;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var failures = 0;
        string? waiting = null;
        while (!stop.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (WaitingFor() is { } reason)
                {
                    if (reason != waiting) log.LogInformation("{Reason}", waiting = reason);
                    await Task.Delay(TimeSpan.FromSeconds(30), stop);
                    continue;
                }
                var response = await RunOnceAsync(stop);
                delay = TimeSpan.FromSeconds(response.IntervalSeconds);
                // Starts once the device is approved. It then keeps itself running until the service stops.
                if (response.State == AgentStates.Active && _jobs.IsCompleted) _jobs = StartJobs(stop);
                if (response.State == AgentStates.Active && _scans.IsCompleted)
                    _scans = Task.Run(() => _updater.ScanRegularlyAsync(() => Connect(store.LoadConfig()!, TimeSpan.FromSeconds(100)), stop), CancellationToken.None);
                if (response.State == AgentStates.Active && _portal.IsCompleted) _portal = Task.Run(() => PortalPipe.ServeAsync(AskForPortalAsync, log, stop), CancellationToken.None);
                try { AutomaticUpdates.Apply(store.Directory, response.ManageUpdates, log); }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException) { log.LogWarning("The setting for automatic updates could not be changed: {Message}", e.Message); }
                if (response.State == AgentStates.Active)
                    _self.Consider(response.Update, () => Connect(store.LoadConfig()!, TimeSpan.FromSeconds(60)), () => !_updater.Restarting && _runner?.TryPause() != false, () => _runner?.Resume(), stop);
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
                try { AutomaticUpdates.RestoreIfAbandoned(store.Directory, log); }
                catch (Exception x) when (x is UnauthorizedAccessException or IOException) { }
            }
            // Jitter keeps many devices from arriving together, for example after a server restart.
            await Task.Delay(delay * (0.9 + Random.Shared.NextDouble() * 0.2), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<PortalView> AskForPortalAsync(PortalQuery query, CancellationToken cancel)
    {
        using var client = Connect(store.LoadConfig()!, TimeSpan.FromSeconds(60));
        try { return await client.PostAsync<PortalQuery, PortalView>("/agent/portal", query, cancel); }
        catch (RejectedException) { return PortalView.Failed("This PC is not approved on your company's server. Tell your IT team."); }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return PortalView.Failed("Your company's server does not have the self-service portal yet."); }
    }

    private async Task StartJobs(CancellationToken stop)
    {
        // The server holds a request open for 90 seconds, so this connection needs more patience.
        _runner = new JobRunner(store, config => Connect(config, TimeSpan.FromSeconds(150)), _updater, log, () => _inventoryStale = true);
        try { await _runner.RunAsync(stop); }
        catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError("The job runner stopped and will start again: {Message}", e.Message); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Why the agent must stay quiet for now, or null when it may contact the server.</summary>
    private string? WaitingFor()
    {
        if (store.LoadConfig() is null) return "Waiting for a configuration.";
        if (store.LoadSeal() is not { } seal) return null;
        if (seal.ReleaseReason(InventoryCollector.HardwareId(), WindowsIdentityInfo.MachineSid(), WindowsIdentityInfo.SetupFinished()) is not { } reason)
            return "Sealed for imaging. Waiting to be deployed to a PC.";
        log.LogInformation("Leaving image mode because {Reason}.", reason);
        store.ClearSeal();
        return null;
    }

    /// <summary>Enrolls if needed, checks in, and sends inventory when the server asks.</summary>
    public async Task<CheckInResponse> RunOnceAsync(CancellationToken cancel)
    {
        var config = store.LoadConfig()!;
        CheckInResponse response;
        if (store.LoadState() is null)
        {
            await EnrollAsync(config, cancel);
            response = await CheckInAsync(config, cancel);
        }
        else
        {
            try { response = await CheckInAsync(config, cancel); }
            catch (RejectedException) when (config.EnrollmentKey is not null)
            {
                // An administrator installed a new package on a device the server no longer accepts.
                log.LogInformation("The server refused this device's identity. Enrolling again with the new key.");
                ResetClient();
                store.Reset();
                await EnrollAsync(config, cancel);
                response = await CheckInAsync(config, cancel);
            }
        }
        // Only now is the key certainly not needed any more.
        if (config.EnrollmentKey is not null) store.SaveConfig(config with { EnrollmentKey = null });
        return response with { IntervalSeconds = Math.Clamp(response.IntervalSeconds, 5, 3600) };
    }

    private async Task<CheckInResponse> CheckInAsync(AgentConfig config, CancellationToken cancel)
    {
        var client = _client ??= Connect(config);
        if (_certificateExpires - DateTime.Now < RenewBefore)
        {
            await RenewAsync(client, cancel);
            ResetClient();
            client = _client = Connect(config);
        }

        if (_inventory is null || _inventoryStale || DateTimeOffset.UtcNow - _inventoryAt > InventoryAge)
        {
            _inventoryStale = false;
            _inventory = InventoryCollector.Collect();
            _inventoryAt = DateTimeOffset.UtcNow;
        }
        var failure = _self.Failure();
        var response = await client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(
            Environment.MachineName, Version, DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64),
            InventoryCollector.LoggedOnUser(), _inventory.Hash, _inventory.Inventory.Domain, SelfUpdater.Architecture, failure), cancel);
        _self.CheckedIn(failure, response.Update is not null);
        if (response.DeviceId is { } id && store.LoadState() is { } state && state.DeviceId != id)
        {
            log.LogInformation("This device's record was merged. It is now device {DeviceId}.", id);
            store.SaveState(state with { DeviceId = id });
        }
        if (response.SendInventory)
        {
            await client.PostAsync("/agent/inventory", _inventory, cancel);
            log.LogInformation("Inventory sent ({Count} programs).", _inventory.Inventory.Software.Count);
        }
        return response;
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

    private ServerClient Connect(AgentConfig config, TimeSpan? timeout = null)
    {
        var state = store.LoadState()!;
        var cert = store.FindCertificate(state.CertThumbprint)
            ?? throw new RejectedException("The device certificate is missing. Run 'beacon-agent reset' and enroll again.");
        if (timeout is null) _certificateExpires = cert.NotAfter;
        return new ServerClient(config.ServerUrl, config.ServerCaPem, cert, timeout);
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
