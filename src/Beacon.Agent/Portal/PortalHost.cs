using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;

namespace Beacon.Agent.Portal;

/// <summary>
/// Shows the portal in the person's own browser, from an address on this PC. That needs no password and no certificate. The page
/// carries a secret that only this person's browser gets, because other people signed in to the same PC can reach the address too.
/// </summary>
public sealed class PortalHost : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);
    private static readonly Dictionary<string, (string File, string Type)> Pages = new()
    {
        ["/"] = ("index.html", "text/html; charset=utf-8"), ["/portal.css"] = ("portal.css", "text/css; charset=utf-8"), ["/portal.js"] = ("portal.js", "text/javascript; charset=utf-8"),
    };
    private sealed record Ask(Guid? App, string? Reason);

    private readonly HttpListener _listener = new();
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string _authority;
    private readonly Func<Guid?, string?, CancellationToken, Task<PortalView>> _ask;
    private long _lastUsed = Environment.TickCount64;

    /// <summary>The secret is in the part after "#", which browsers do not send or put into logs.</summary>
    public string Url => $"http://{_authority}/#{_secret}";

    public PortalHost(Func<Guid?, string?, CancellationToken, Task<PortalView>> ask)
    {
        _ask = ask;
        for (var tries = 0; ; tries++)
        {
            _authority = $"localhost:{FreePort()}";
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add($"http://{_authority}/");
            try { _listener.Start(); return; }
            catch (HttpListenerException) when (tries < 5) { _listener = new HttpListener(); }
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Runs until the page has been closed for a while.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using var watch = new Timer(_ => { if (Environment.TickCount64 - Interlocked.Read(ref _lastUsed) > Idle.TotalMilliseconds) _listener.Stop(); }, null, 30_000, 30_000);
        await using var end = stop.Register(_listener.Stop);
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => AnswerAsync(context, stop), CancellationToken.None);
        }
    }

    private async Task AnswerAsync(HttpListenerContext context, CancellationToken stop)
    {
        var (request, response) = (context.Request, context.Response);
        try
        {
            var headers = response.Headers;
            headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cache-Control"] = "no-store";
            var path = request.Url?.AbsolutePath ?? "";
            // The name check stops web sites that point their own name at this PC.
            if (request.UserHostName != _authority) response.StatusCode = 404;
            else if (request.HttpMethod == "GET" && Pages.TryGetValue(path, out var page)) await SendAsync(response, page.Type, Load(page.File));
            else if (path != "/apps" || request.HttpMethod != "POST") response.StatusCode = 404;
            else if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Headers["X-Portal"] ?? ""), Encoding.UTF8.GetBytes(_secret))) response.StatusCode = 403;
            else if (request.ContentLength64 is < 0 or > 10_000) response.StatusCode = 413;
            else
            {
                Interlocked.Exchange(ref _lastUsed, Environment.TickCount64);
                var ask = await JsonSerializer.DeserializeAsync<Ask>(request.InputStream, JsonSerializerOptions.Web, stop);
                PortalView view;
                try { view = await _ask(ask?.App, ask?.Reason, stop); }
                catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidDataException) { view = PortalView.Failed("The Outrider agent on this PC did not answer. Try again in a moment."); }
                await SendAsync(response, "application/json", JsonSerializer.SerializeToUtf8Bytes(view, JsonSerializerOptions.Web));
            }
        }
        catch (JsonException) { response.StatusCode = 400; }
        catch (Exception e) when (e is HttpListenerException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally { try { response.Close(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { } }
    }

    private static async Task SendAsync(HttpListenerResponse response, string type, byte[] body)
    {
        response.ContentType = type;
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body);
    }

    private static byte[] Load(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"portal/{file}") ?? throw new InvalidOperationException($"{file} is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public void Dispose() => _listener.Close();
}
