namespace LocalShare.Core;

internal static class Download
{
    /// <summary>Preuzima datoteku. onSize dobiva veličinu prije početka i smije odustati iznimkom. "who" je u instrumentalu: "računalom Ured".</summary>
    public static async Task SaveAsync(HttpClient http, string address, string target, long maxSize, Action<long> onSize, Action<double> progress,
        string who, Func<HttpResponseMessage, CancellationToken, Task<Exception>> failure, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            if (!response.IsSuccessStatusCode) throw await failure(response, idle.Token);
            if (response.Content.Headers.ContentLength is not { } size || size <= 0 || size > maxSize) throw new PeerException($"Veza s {who}: neispravan odgovor.");
            onSize(size);
            await using var body = await response.Content.ReadAsStreamAsync(idle.Token);
            await using var file = File.Create(target);
            var buffer = new byte[1 << 18];
            for (long done = 0; done < size;)
            {
                var n = await body.ReadAsync(buffer, idle.Token);
                if (n == 0) throw new PeerException($"Veza s {who} je prekinuta.");
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                await file.WriteAsync(buffer.AsMemory(0, n), idle.Token);
                progress((double)(done += n) / size);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new PeerException($"Veza s {who} ne odgovara."); }
        catch (Exception e) when (e is HttpRequestException or HttpIOException) { throw new PeerException($"Veza s {who} je prekinuta.", null, e); }
    }
}
