using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent.Portal;

/// <summary>
/// The link between a person's portal window and the agent service. The service asks Windows who is calling, so nobody can
/// pass as someone else on the PC, and only the service talks to the server.
/// </summary>
public static class PortalPipe
{
    public const string Name = "outrider-portal";
    private const int MaxMessage = 4 << 20, Listeners = 8;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(75);

    /// <summary>Runs inside the service.</summary>
    /// <param name="ask">Sends a question to the server.</param>
    public static async Task ServeAsync(Func<PortalQuery, CancellationToken, Task<PortalView>> ask, ILogger log, CancellationToken stop)
    {
        // Being first matters: a program that already owns the name could answer in the agent's place.
        while (true)
        {
            try
            {
                var first = Create(PipeOptions.FirstPipeInstance);
                await Task.WhenAll(Enumerable.Range(0, Listeners).Select(i => ListenAsync(i == 0 ? first : Create(), ask, log, stop)));
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("The self-service portal is unavailable: {Message}", e.Message);
                await Task.Delay(TimeSpan.FromMinutes(5), stop);
            }
        }
    }

    private static NamedPipeServerStream Create(PipeOptions more = PipeOptions.None)
    {
        var security = new PipeSecurity();
        void Rule(WellKnownSidType who, PipeAccessRights rights, AccessControlType type) => security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(who, null), rights, type));
        Rule(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny); // Only from this PC.
        Rule(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow);
        return NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, Listeners, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | more, 0, 0, security);
    }

    /// <summary>
    /// Asks Windows who is on the other end. This borrows the caller's identity for a moment. It happens on a thread of its own,
    /// because the identity otherwise stays with the work that follows, which must run as the service.
    /// </summary>
    private static (string? Sid, string? Name) Caller(NamedPipeServerStream pipe)
    {
        (string?, string?) found = default;
        Exception? problem = null;
        var thread = new Thread(() =>
        {
            try
            {
                pipe.RunAsClient(() =>
                {
                    using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                    found = (caller.User?.Value, caller.Name);
                });
            }
            catch (Exception e) { problem = e; }
        });
        thread.UnsafeStart();
        thread.Join();
        if (problem is not null) throw new IOException("The caller could not be identified.", problem);
        using var borrowed = WindowsIdentity.GetCurrent(ifImpersonating: true);
        return borrowed is null ? found : throw new InvalidOperationException("The caller's identity is still in use.");
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Func<PortalQuery, CancellationToken, Task<PortalView>> ask, ILogger log, CancellationToken stop)
    {
        await using (pipe)
            while (true)
            {
                await pipe.WaitForConnectionAsync(stop);
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    limit.CancelAfter(TimeSpan.FromSeconds(10));
                    var query = await ReadAsync<PortalQuery>(pipe, limit.Token);
                    var (sid, name) = Caller(pipe);
                    limit.CancelAfter(Patience);
                    PortalView view;
                    if (sid is null) view = PortalView.Failed("Windows could not confirm who you are.");
                    else
                        try { view = await ask(query with { UserSid = sid, UserName = string.IsNullOrEmpty(name) ? sid : name }, limit.Token); }
                        catch (Exception e) when (!stop.IsCancellationRequested)
                        {
                            log.LogWarning("The self-service portal could not reach the server: {Message}", (e.InnerException ?? e).Message);
                            view = PortalView.Failed("Your company's server cannot be reached right now. Check the network connection.");
                        }
                    await WriteAsync(pipe, view, limit.Token);
                    pipe.WaitForPipeDrain();
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is IOException or OperationCanceledException or JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException) { }
                finally { if (pipe.IsConnected || !stop.IsCancellationRequested) try { pipe.Disconnect(); } catch (InvalidOperationException) { } }
            }
    }

    /// <summary>Runs as the person who opened the portal.</summary>
    public static async Task<PortalView> AskAsync(Guid? package, string? reason, CancellationToken cancel)
    {
        // Identification lets the service see who is asking, but not act in that person's name.
        await using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(TimeSpan.FromSeconds(5), cancel); }
        catch (TimeoutException) { return PortalView.Failed("This PC is not connected to your company's server yet. Try again in a few minutes."); }
        if (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            return PortalView.Failed("Another program is answering in place of the Outrider agent. Tell your IT team.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Patience + TimeSpan.FromSeconds(5));
        await WriteAsync(pipe, new PortalQuery("", "", package, reason), limit.Token);
        return await ReadAsync<PortalView>(pipe, limit.Token);
    }

    private static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancel)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        var message = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, body.Length);
        body.CopyTo(message, 4);
        await stream.WriteAsync(message, cancel);
        await stream.FlushAsync(cancel);
    }

    private static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancel)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (length is <= 0 or > MaxMessage) throw new InvalidDataException();
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancel);
        return JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web) ?? throw new InvalidDataException();
    }
}
