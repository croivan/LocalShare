using System.Net;

namespace LocalShare.Core;

/// <summary>
/// Izdanja na GitHubu. Čita se samo broj zadnje verzije i, na zahtjev, paket. Paketu se vjeruje zbog potpisa, a ne zato
/// što je s GitHuba.
/// </summary>
internal sealed class OnlineReleases(string repository) : IDisposable
{
    // Preusmjeravanje na ".../releases/tag/v1.2.3" otkriva zadnju verziju bez prijave i bez ograničenja koje ima GitHubov API.
    private readonly HttpClient _check = Create(redirect: false);
    private readonly HttpClient _download = Create(redirect: true);

    private static HttpClient Create(bool redirect)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = redirect, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LocalShare");
        return http;
    }

    /// <summary>Zadnja objavljena verzija ili null ako još nema nijedne.</summary>
    public async Task<Version?> LatestAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            // Ako se repozitorij preimenuje, GitHub prvo preusmjeri na novu adresu istog pitanja.
            var address = new Uri(repository + "/releases/latest");
            for (var hop = 0; hop < 4; hop++)
            {
                using var response = await _check.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if (response.Headers.Location is not { } location) throw new UpdateException($"GitHub je odgovorio neočekivano ({(int)response.StatusCode}).");
                address = new Uri(address, location);
                if (address.AbsolutePath.Split("/releases/tag/v") is [_, var tag]) return UpdatePackage.ParseVersion(tag);
                if (!address.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)) return null;
            }
            return null;
        }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new UpdateException("GitHub nije dostupan. Provjeri internetsku vezu.", e);
        }
    }

    public Task DownloadAsync(Version version, string target, long maxSize, Action<long> onSize, Action<double> progress, CancellationToken ct) =>
        Download.SaveAsync(_download, $"{repository}/releases/download/v{version.ToString(3)}/{UpdatePackage.FileName}", target, maxSize, onSize, progress, "GitHubom",
            (response, _) => Task.FromResult<Exception>(new UpdateException($"GitHub nije poslao nadogradnju ({(int)response.StatusCode}). Pokušaj ponovno kasnije.")), ct);

    public void Dispose()
    {
        _check.Dispose();
        _download.Dispose();
    }
}
