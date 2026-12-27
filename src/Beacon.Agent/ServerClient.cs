using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Beacon.Agent;

/// <summary>The server refused this device or its enrollment key. Retrying quickly will not help.</summary>
public sealed class RejectedException(string message) : Exception(message);

public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly X509Certificate2 _ca;

    public ServerClient(string serverUrl, string caPem, X509Certificate2? clientCertificate, TimeSpan? timeout = null)
    {
        var uri = new Uri(serverUrl);
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("ServerUrl must start with https://");
        _ca = X509Certificate2.CreateFromPem(caPem);
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => IsOurServer(cert, errors);
        if (clientCertificate is not null)
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCertificate;
        _http = new HttpClient(handler) { BaseAddress = uri, Timeout = timeout ?? TimeSpan.FromSeconds(60) };
    }

    /// <summary>Trusts only our own CA. Certificates trusted by Windows in general are not enough.</summary>
    private bool IsOurServer(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (cert is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        using var copy = new X509Certificate2(cert);
        return chain.Build(copy);
    }

    public async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancel)
    {
        using var response = await SendAsync(path, body, cancel);
        return await response.Content.ReadFromJsonAsync<TResponse>(cancel) ?? throw new HttpRequestException("Empty response.");
    }

    public async Task PostAsync<TRequest>(string path, TRequest body, CancellationToken cancel) =>
        (await SendAsync(path, body, cancel)).Dispose();

    /// <summary>Starts a download at a position. The client's time limit covers only the answer, not the body.</summary>
    public async Task<HttpResponseMessage> GetAsync(string path, long from, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
        return Check(path, await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel));
    }

    private async Task<HttpResponseMessage> SendAsync<TRequest>(string path, TRequest body, CancellationToken cancel) =>
        Check(path, await _http.PostAsJsonAsync(path, body, cancel));

    private static HttpResponseMessage Check(string path, HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Forbidden) throw new RejectedException($"The server refused {path}.");
            throw new HttpRequestException($"{path} returned {(int)response.StatusCode}.", null, response.StatusCode);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _ca.Dispose();
    }
}
