using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LocalShare.Core;

/// <summary>
/// Obrnute veze. Kad se jedno računalo ne može spojiti na drugo (macOS bez dopuštenja za lokalnu mrežu, vatrozid),
/// ono drugo mu otvori nekoliko praznih veza i drži ih spremnima. Blokirano računalo kroz njih šalje svoje zahtjeve.
/// Kroz vezu ide potpuna TLS sesija s provjerom oba certifikata, kao i izravno; ovdje se samo prenose bajtovi.
/// </summary>
internal sealed class Links(Func<string, int, string, string, PeerClient> dial, Func<int> ownPort, CancellationToken stop)
{
    public const string Path = "/api/link";
    private const string Protocol = "slanje-veza";
    private const int Spare = 4;
    private const int MaxPeers = 32;
    private const long WantedForMs = 45_000;
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

    // ---------- Blokirana strana: čuva veze koje su joj otvorene ----------

    private sealed class Parked(Stream stream)
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Stream Stream { get; } = stream;
        public Task Closed => _closed.Task;
        public void Close() => _closed.TrySetResult();
    }

    private readonly ConcurrentDictionary<string, Channel<Parked>> _parked = [];

    /// <summary>Stigla je nova veza od tog računala.</summary>
    public event Action<string>? Arrived;

    public bool Has(string peerId) => _parked.TryGetValue(peerId, out var c) && c.Reader.Count > 0;

    public async Task AcceptAsync(HttpContext ctx, string peerId)
    {
        if (ctx.Features.Get<IHttpUpgradeFeature>() is not { IsUpgradableRequest: true } upgrade || ctx.Request.Headers.Upgrade != Protocol ||
            (!_parked.ContainsKey(peerId) && _parked.Count >= MaxPeers))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        ctx.Response.Headers.Upgrade = Protocol;
        var parked = new Parked(await upgrade.UpgradeAsync());
        await using var a = ctx.RequestAborted.Register(parked.Close);
        await using var b = stop.Register(parked.Close);
        var channel = _parked.GetOrAdd(peerId, _ => Channel.CreateBounded<Parked>(
            new BoundedChannelOptions(Spare) { FullMode = BoundedChannelFullMode.DropOldest }, dropped => dropped.Close()));
        channel.Writer.TryWrite(parked);
        Arrived?.Invoke(peerId);
        await parked.Closed; // Kestrel zatvara vezu kad se vratimo
    }

    /// <summary>Uzima jednu spremnu vezu i provjerava je li živa. Ako je nema, čeka da stigne.</summary>
    public async ValueTask<Stream> TakeAsync(string peerId, CancellationToken ct)
    {
        while (true)
        {
            if (!_parked.TryGetValue(peerId, out var channel)) throw new IOException("Nema spremne veze.");
            var parked = await channel.Reader.ReadAsync(ct);
            if (parked.Closed.IsCompleted) continue;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(1.5));
                var signal = new byte[] { 1 };
                await parked.Stream.WriteAsync(signal, limit.Token);
                await parked.Stream.FlushAsync(limit.Token);
                await parked.Stream.ReadExactlyAsync(signal, limit.Token);
                return new LinkStream(parked.Stream, parked.Close);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                parked.Close(); // druga strana je u međuvremenu nestala
            }
            catch
            {
                parked.Close();
                throw;
            }
        }
    }

    // ---------- Strana koja se može spojiti: otvara veze ----------

    private sealed class Wanted
    {
        public string Address = "";
        public int Port;
        public long Until;
        public int Idle;
    }

    private readonly ConcurrentDictionary<string, Wanted> _wanted = [];
    private readonly ConcurrentDictionary<int, string> _bridges = [];

    /// <summary>Ako zahtjev dolazi kroz obrnutu vezu, vraća pravu adresu računala umjesto naše vlastite.</summary>
    public string? RealAddress(IPAddress address, int port) => IPAddress.IsLoopback(address) && _bridges.TryGetValue(port, out var real) ? real : null;

    /// <summary>Drugo računalo nam je reklo može li se samo spojiti na nas.</summary>
    public void Want(string peerId, string address, int port, bool needed)
    {
        if (!needed)
        {
            if (_wanted.TryRemove(peerId, out var old)) old.Until = 0;
            return;
        }
        if (!_wanted.ContainsKey(peerId) && _wanted.Count >= MaxPeers) return;
        var w = _wanted.GetOrAdd(peerId, _ => new Wanted());
        (w.Address, w.Port, w.Until) = (address, port, Environment.TickCount64 + WantedForMs);
        Fill(peerId, w);
    }

    private void Fill(string peerId, Wanted w)
    {
        while (!stop.IsCancellationRequested && Environment.TickCount64 < w.Until)
        {
            if (Interlocked.Increment(ref w.Idle) > Spare)
            {
                Interlocked.Decrement(ref w.Idle);
                return;
            }
            _ = Task.Run(() => HoldAsync(peerId, w));
        }
    }

    private async Task HoldAsync(string peerId, Wanted w)
    {
        var idle = true;
        try
        {
            var address = w.Address;
            using var client = dial(address, w.Port, peerId, "Računalo");
            await using var link = await client.UpgradeAsync(Path, Protocol, stop);
            var signal = new byte[1];
            // Povremeno se probudi da se ne drže veze koje više nikome ne trebaju.
            var ready = link.ReadExactlyAsync(signal, stop).AsTask();
            while (await Task.WhenAny(ready, Task.Delay(Retry, stop)) != ready)
                if (Environment.TickCount64 > w.Until) return;
            await ready;

            idle = false;
            Interlocked.Decrement(ref w.Idle);
            Fill(peerId, w);
            await BridgeAsync(link, signal, address);
        }
        catch (Exception e) when (e is PeerException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!idle || stop.IsCancellationRequested) return;
            try { await Task.Delay(Retry, stop); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            if (idle)
            {
                Interlocked.Decrement(ref w.Idle);
                Fill(peerId, w);
            }
        }
    }

    private async Task BridgeAsync(Stream link, byte[] signal, string address)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _bridges[port] = address;
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, ownPort()), stop);
            await using var self = new NetworkStream(socket);
            await link.WriteAsync(signal, stop);
            await link.FlushAsync(stop);

            using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Task[] both = [link.CopyToAsync(self, 128 * 1024, done.Token), self.CopyToAsync(link, 128 * 1024, done.Token)];
            await Task.WhenAny(both);
            // Zadnji odgovor još može biti na putu.
            await Task.WhenAny(Task.WhenAll(both), Task.Delay(1000, CancellationToken.None));
            await done.CancelAsync();
            try { await Task.WhenAll(both); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally { _bridges.TryRemove(port, out _); }
    }

    /// <summary>Javlja kad je veza potrošena, da je poslužitelj može zatvoriti.</summary>
    private sealed class LinkStream(Stream inner, Action closed) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) closed();
            base.Dispose(disposing);
        }
    }
}
