using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LocalShare.Core;

/// <summary>
/// Šifrirana veza prema jednom računalu. Oba kraja pokazuju certifikat; ako je zadan očekivani Id,
/// veza prema bilo kome drugome se odbija.
/// </summary>
internal sealed class PeerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _name;
    private string? _remoteId;

    public PeerClient(DeviceIdentity me, string address, int port, string? expectedId, string name,
        Func<CancellationToken, ValueTask<Stream>>? connect = null)
    {
        _name = name;
        _remoteId = expectedId;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificateContext = SslStreamCertificateContext.Create(me.Certificate, null, offline: true),
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    var id = DeviceIdentity.IdOf(cert);
                    // Bez očekivanog Id-a prva veza ga određuje, a sve sljedeće se moraju slagati.
                    return (Interlocked.CompareExchange(ref _remoteId, id, null) ?? id) == id;
                },
            },
        };
        if (connect is not null) handler.ConnectCallback = (_, ct) => connect(ct);
        _http = new HttpClient(handler)
        {
            BaseAddress = new UriBuilder("https", address, port).Uri,
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }

    public string? RemoteId => _remoteId;

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, body.GetType()) }, ct, timeout);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new JsonException();
        }
        catch (JsonException e)
        {
            throw new PeerException($"{_name} je poslalo odgovor koji ne razumijem. Imaju li oba računala istu verziju?", null, e);
        }
    }

    public async Task PostAsync(string path, object body, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, body.GetType()) }, ct, timeout);
    }

    public async Task PutAsync(string path, HttpContent content, CancellationToken ct)
    {
        using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Put, path) { Content = content }, ct, null);
    }

    public async Task<T?> TryGetAsync<T>(string path, TimeSpan timeout) where T : class
    {
        try
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), CancellationToken.None, timeout);
            return await response.Content.ReadFromJsonAsync<T>();
        }
        catch (Exception e) when (e is PeerException or JsonException or HttpRequestException or IOException)
        {
            return null;
        }
    }

    public Task DownloadAsync(string path, string target, long maxSize, Action<long> onSize, Action<double> progress, CancellationToken ct) =>
        Download.SaveAsync(_http, path, target, maxSize, onSize, progress, "računalom " + _name, async (response, token) => await FailureAsync(response, token), ct);

    /// <summary>Pretvara vezu u običan dvosmjerni tok bajtova.</summary>
    public async Task<Stream> UpgradeAsync(string path, string protocol, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path) { Version = System.Net.HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.ParseAdd(protocol);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.SwitchingProtocols) return await response.Content.ReadAsStreamAsync(ct);
            response.Dispose();
            throw new PeerException($"{_name} ne podržava obrnute veze.");
        }
        catch (HttpRequestException e) { throw new PeerException($"Veza s računalom {_name} nije uspjela.", null, e); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new PeerException($"{_name} ne odgovara."); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct, TimeSpan? timeout)
    {
        using var _ = request;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) linked.CancelAfter(t);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PeerException($"{_name} ne odgovara. Je li uključeno i na istoj mreži?");
        }
        catch (HttpRequestException e)
        {
            throw new PeerException($"Veza s računalom {_name} nije uspjela ili je prekinuta.", null, e);
        }
        if (response.IsSuccessStatusCode) return response;

        using (response) throw await FailureAsync(response, ct);
    }

    private async Task<PeerException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string code;
        try { code = (await response.Content.ReadFromJsonAsync<ErrorDto>(ct))?.Code ?? "?"; }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException or NotSupportedException) { code = ((int)response.StatusCode).ToString(); }
        return new PeerException(ErrorCodes.Describe(code, _name), code);
    }

    public void Dispose() => _http.Dispose();
}
