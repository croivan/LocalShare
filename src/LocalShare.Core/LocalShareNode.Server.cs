using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LocalShare.Core;

public sealed partial class LocalShareNode
{
    private const string PeerIdKey = "peer";
    private WebApplication? _app;
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }


    private async Task StartServerAsync()
    {
        try
        {
            await ListenAsync(_options.PreferredPort);
        }
        catch (IOException e) when (e.InnerException is AddressInUseException && _options.PreferredPort != 0)
        {
            await ListenAsync(0);
        }
    }

    private async Task ListenAsync(int port)
    {
        // Prazan builder: ne čita appsettings.json ni varijable okoline, pa nitko izvana ne mijenja što slušamo.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRoutingCore();
        // Bez ovoga poslužitelj na Macu presretne nalog za gašenje (SIGTERM): ugasi samo sebe, a program ostane otvoren bez mreže.
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 200;
            k.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
            k.Limits.MinRequestBodyDataRate = null; // spora mreža nije greška; zastoje hvata LoopAsync
            k.Listen(_options.LoopbackOnly ? IPAddress.Loopback : IPAddress.Any, port, l => l.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = _me.Certificate,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                // Samopotpisani certifikati su očekivani. Tko smije što, odlučuje se po otisku u Authorize.
                ClientCertificateValidation = (_, _, _) => true,
            }));
        });

        var app = builder.Build();
        app.Use(Authorize);
        app.UseRouting();
        app.MapPost("/api/hello", OnHello);
        app.MapGet(Links.Path, (HttpContext ctx) => _links.AcceptAsync(ctx, PeerOf(ctx)));
        app.MapPost("/api/pair/start", OnPairStart);
        app.MapPost("/api/pair/reveal", OnPairReveal);
        app.MapPost("/api/pair/confirm", OnPairConfirm);
        app.MapPost("/api/pair/cancel", OnPairCancel);
        app.MapPost("/api/transfer/offer", OnOffer);
        app.MapPut("/api/transfer/{id}/files/{index:int}", OnFile);
        app.MapPost("/api/transfer/{id}/finish", OnFinish);
        app.MapPost("/api/transfer/{id}/cancel", OnCancel);
        app.MapGet("/api/transfer/{id}/state", OnState);
        app.MapGet("/api/update", OnUpdate);
        MapSync(app);
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        _app = app;
        Port = new Uri(app.Urls.First()).Port;
    }

    private async Task StopServerAsync()
    {
        if (_app is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _app.StopAsync(limit.Token);
        await _app.DisposeAsync();
    }

    /// <summary>Sve osim javljanja i uparivanja dopušteno je samo uparenim uređajima.</summary>
    private async Task Authorize(HttpContext ctx, RequestDelegate next)
    {
        if (ctx.Connection.ClientCertificate is not { } cert)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var id = DeviceIdentity.IdOf(cert);
        ctx.Items[PeerIdKey] = id;
        if (Settings.Find(id) is null)
        {
            var path = ctx.Request.Path;
            if (path != "/api/hello" && path != Links.Path && !path.StartsWithSegments("/api/pair"))
            {
                await Error(ErrorCodes.NotPaired, StatusCodes.Status403Forbidden).ExecuteAsync(ctx);
                return;
            }
        }
        if (!ctx.Request.Path.StartsWithSegments("/api/transfer") && !ctx.Request.Path.StartsWithSegments("/api/sync") &&
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 16 * 1024;

        try
        {
            await next(ctx);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
    }

    private static string PeerOf(HttpContext ctx) => (string)ctx.Items[PeerIdKey]!;
    private static IResult Error(string code, int status = StatusCodes.Status409Conflict) => Results.Json(new ErrorDto(code), statusCode: status);

    private IResult OnHello(HttpContext ctx, HelloDto dto)
    {
        if (ctx.Connection.RemoteIpAddress is { } ip)
            _directory.OnHello(PeerOf(ctx), Names.Clean(dto.Name, "Nepoznato računalo"), _links.RealAddress(ip, ctx.Connection.RemotePort) ?? ip.MapToIPv4().ToString(), dto.Port);
        return Results.Json(Hello() with { NeedsLink = _directory.NeedsLink(PeerOf(ctx)) });
    }

    // ---------- Uparivanje (strana koja prima zahtjev) ----------

    private IResult OnPairStart(HttpContext ctx, PairStartDto dto)
    {
        if (dto.Commitment is not { Length: SHA256.HashSizeInBytes }) return Error(ErrorCodes.BadRequest, 400);
        var pair = new PendingPair
        {
            Session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            PeerId = PeerOf(ctx),
            PeerName = Names.Clean(dto.Name, "Nepoznato računalo"),
            Commitment = dto.Commitment,
            Nonce = RandomNumberGenerator.GetBytes(PairingCode.NonceSize),
        };
        return TryBeginPairing(pair)
            ? Results.Json(new PairStartReply(pair.Session, pair.Nonce, Settings.DeviceName))
            : Error(ErrorCodes.Busy);
    }

    private PendingPair? FindPair(HttpContext ctx, string? session)
    {
        lock (_pairLock)
            return _pending is { Session.Length: > 0 } p && p.Session == session && p.PeerId == PeerOf(ctx) ? p : null;
    }

    private IResult OnPairReveal(HttpContext ctx, PairRevealDto dto)
    {
        if (FindPair(ctx, dto.Session) is not { } pair) return Error(ErrorCodes.Gone);
        PairingSession ui;
        lock (_pairLock)
        {
            if (pair.Ui is not null || dto.Nonce is not { Length: PairingCode.NonceSize } ||
                !CryptographicOperations.FixedTimeEquals(PairingCode.Commit(dto.Nonce), pair.Commitment))
            {
                if (pair.Ui is null) _pending = null;
                return Error(ErrorCodes.BadRequest, 400);
            }
            ui = pair.Ui = new PairingSession(pair.PeerId, pair.PeerName,
                PairingCode.Compute(pair.PeerId, Id, dto.Nonce, pair.Nonce), incoming: true);
        }
        PairingStarted?.Invoke(ui);
        _ = ExpireAsync(pair, ui);
        return Results.Json(new { });
    }

    private async Task ExpireAsync(PendingPair pair, PairingSession ui)
    {
        try { await ui.Completion.WaitAsync(PairingTimeout + ShortCall, _stop.Token); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            ui.Complete(PairingOutcome.Failed, "Vrijeme za uparivanje je isteklo.");
        }
        EndPairing(pair);
    }

    private async Task<IResult> OnPairConfirm(HttpContext ctx, PairSessionDto dto)
    {
        if (FindPair(ctx, dto.Session) is not { Ui: { } ui } pair) return Error(ErrorCodes.Gone);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _stop.Token);
        bool accepted;
        try
        {
            accepted = await ui.Decision.WaitAsync(PairingTimeout, linked.Token);
        }
        catch (TimeoutException)
        {
            accepted = false;
        }
        catch (OperationCanceledException)
        {
            ui.Complete(PairingOutcome.Failed, "Veza je prekinuta.");
            throw;
        }
        // Netko je u međuvremenu otkazao: ne vjeruj, iako je korisnik možda potvrdio.
        if (ui.Completion.IsCompleted) accepted = false;
        if (accepted)
        {
            Settings.Trust(pair.PeerId, pair.PeerName);
            PeersChanged?.Invoke();
        }
        ui.Complete(accepted ? PairingOutcome.Paired : PairingOutcome.Rejected);
        return Results.Json(new PairConfirmReply(accepted));
    }

    private IResult OnPairCancel(HttpContext ctx, PairSessionDto dto)
    {
        if (FindPair(ctx, dto.Session) is { } pair)
        {
            pair.Ui?.Complete(PairingOutcome.Rejected);
            EndPairing(pair);
        }
        return Results.Json(new { });
    }

    // ---------- Primanje ----------

    private readonly HashSet<string> _offering = [];

    private async Task<IResult> OnOffer(HttpContext ctx, OfferDto offer)
    {
        var peerId = PeerOf(ctx);
        if (Settings.Find(peerId) is not { } device) return Error(ErrorCodes.NotPaired, 403);
        if (!ReceiveSession.IsValid(offer)) return Error(ErrorCodes.BadRequest, 400);

        var folder = Settings.ReceiveFolder;
        var total = offer.Files.Sum(f => f.Size);
        try
        {
            Directory.CreateDirectory(folder);
            if (FreeSpace(folder) is { } free && free - 50_000_000 < total) return Error(ErrorCodes.NoSpace);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Error(ErrorCodes.CannotWrite);
        }

        if (!device.AutoAccept)
        {
            lock (_offering) if (!_offering.Add(peerId)) return Error(ErrorCodes.Busy);
            var ui = new IncomingOffer(peerId, device.Name, offer);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _stop.Token);
                OfferReceived?.Invoke(ui);
                if (!await ui.Decision.WaitAsync(OfferTimeout, linked.Token)) return Error(ErrorCodes.Rejected);
            }
            catch (TimeoutException)
            {
                return Error(ErrorCodes.NoAnswer);
            }
            finally
            {
                ui.Reject(); // zatvara prozor ako je pošiljatelj odustao; nakon odluke nema učinka
                lock (_offering) _offering.Remove(peerId);
            }
            // Uređaj je možda uklonjen dok je pitanje stajalo otvoreno.
            if (Settings.Find(peerId) is null) return Error(ErrorCodes.NotPaired, 403);
        }

        var transfer = new Transfer(peerId, device.Name, incoming: true, TransferTitle.For(offer))
        {
            TotalBytes = total,
            TotalFiles = offer.Files.Count,
        };
        ReceiveSession session;
        try
        {
            session = ReceiveSession.Create(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), transfer, offer, folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Error(ErrorCodes.CannotWrite);
        }
        transfer.Advance(TransferState.Running);
        _receiving[session.Id] = session;
        TransferAdded?.Invoke(transfer);
        return Results.Json(new OfferReply(session.Id));
    }

    internal static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (ArgumentException) { return null; } // mrežna mapa (\\server\...) nema slovo diska
    }

    private ReceiveSession? FindReceiving(HttpContext ctx, string id) =>
        _receiving.TryGetValue(id, out var s) && s.Transfer.PeerId == PeerOf(ctx) ? s : null;

    private async Task<IResult> OnFile(HttpContext ctx, string id, int index)
    {
        if (FindReceiving(ctx, id) is not { } session) return Error(ErrorCodes.Gone);
        var transfer = session.Transfer;
        if (transfer.State != TransferState.Running) return Error(ErrorCodes.Cancelled);
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
        transfer.Touch();
        try
        {
            return await session.ReceiveAsync(index, ctx.Request.ContentLength, ctx.Request.Body, ctx.RequestAborted) is { } code
                ? Error(code)
                : Results.Json(new { });
        }
        catch (Exception e) when (e is OperationCanceledException or ConnectionLostException)
        {
            if (!transfer.IsActive)
            {
                session.Cleanup();
                return Error(ErrorCodes.Cancelled);
            }
            // Pošiljatelj je možda samo preskočio datoteku; ako se ne javi za 15 s, prijenos je gotov.
            transfer.MarkStale(IdleLimitMs - 15_000);
            return Error(ErrorCodes.Gone);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var full = FreeSpace(Settings.ReceiveFolder) is < 1_000_000 || (e.HResult & 0xFFFF) is 112 or 39;
            transfer.Fail(full ? "Na disku nema dovoljno mjesta." : "Ne mogu pisati u mapu za primanje: " + e.Message);
            session.Cleanup();
            return Error(full ? ErrorCodes.NoSpace : ErrorCodes.CannotWrite);
        }
    }

    private IResult OnFinish(HttpContext ctx, string id)
    {
        if (FindReceiving(ctx, id) is not { } session) return Error(ErrorCodes.Gone);
        if (session.Transfer.State != TransferState.Running) return Error(ErrorCodes.Cancelled);
        session.Finish();
        return Results.Json(new { });
    }

    private IResult OnCancel(HttpContext ctx, string id)
    {
        if (FindReceiving(ctx, id) is { } session)
        {
            session.Transfer.Fail($"{session.Transfer.PeerName}: slanje je prekinuto na tom računalu.");
            session.Cleanup();
        }
        return Results.Json(new { });
    }

    private IResult OnState(HttpContext ctx, string id) =>
        FindReceiving(ctx, id) is { } s ? Results.Json(new TransferStateDto(s.Transfer.State.ToString())) : Error(ErrorCodes.Gone);
}
