using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LocalShare.Core;

public sealed partial class LocalShareNode
{
    private readonly ConcurrentDictionary<string, SyncSession> _syncs = [];

    /// <summary>Druga strana predlaže sinkronizaciju mape. Stiže s pozadinske dretve.</summary>
    public event Action<SyncInvite>? SyncInvited;
    public event Action? SyncsChanged;

    public SyncStatus SyncStatusOf(string id) => _syncs.TryGetValue(id, out var s) ? s.Status : new SyncStatus(SyncState.Checking);
    public IReadOnlyList<string> SyncNoticesOf(string id) => _syncs.TryGetValue(id, out var s) ? s.Notices : [];
    public void ClearSyncNotices(string id) { if (_syncs.TryGetValue(id, out var s)) s.ClearNotices(); }
    public bool IsSyncing => _syncs.Values.Any(s => s.Status.State == SyncState.Syncing);

    /// <summary>Koš mape, ili null ako u njemu još nema ničega.</summary>
    public string? SyncTrashOf(string id) => _syncs.TryGetValue(id, out var s) && Directory.Exists(s.TrashFolder) ? s.TrashFolder : null;

    private void StartSyncs()
    {
        _directory.Changed += () => { foreach (var s in _syncs.Values) s.OnPeersChanged(); };
        foreach (var folder in Settings.Syncs) StartSync(folder);
    }

    private void StartSync(SyncFolder folder)
    {
        var session = new SyncSession(folder, Settings, _options.DataDir, _directory.Find, Connect, Activity);
        _syncs[folder.Id] = session;
        session.Start();
        session.OnPeersChanged();
    }

    /// <summary>Zašto se mapa ne može sinkronizirati, ili null ako može.</summary>
    public string? CheckSyncFolder(string folder)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch (ArgumentException) { return "Putanja mape nije ispravna."; }
        if (Path.GetPathRoot(full) is { } root && Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(full))
            return "Cijeli disk se ne može sinkronizirati. Odaberi mapu na njemu.";
        var inside = full + Path.DirectorySeparatorChar;
        if (_options.InstallDir is { } program && (Path.TrimEndingDirectorySeparator(program) + Path.DirectorySeparatorChar).StartsWith(inside, StringComparison.OrdinalIgnoreCase))
            return "U toj je mapi sam program LocalShare, pa bi ga drugo računalo moglo zamijeniti ili obrisati. Odaberi drugu mapu.";
        foreach (var special in (string[])[Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.GetFullPath(_options.DataDir)])
            if ((special + Path.DirectorySeparatorChar).StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                return "To je prevelika mapa, sadrži i postavke programa. Odaberi neku mapu unutar nje.";
        foreach (var other in Settings.Syncs)
        {
            var theirs = Path.TrimEndingDirectorySeparator(other.Folder) + Path.DirectorySeparatorChar;
            if (theirs.StartsWith(inside, StringComparison.OrdinalIgnoreCase) || inside.StartsWith(theirs, StringComparison.OrdinalIgnoreCase))
                return $"Preklapa se s mapom „{other.Name}” koja se već sinkronizira.";
        }
        try
        {
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, ".slanje-proba-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "U tu mapu se ne može pisati."; }
        return null;
    }

    /// <summary>Predlaže sinkronizaciju drugom računalu i čeka da je ondje netko prihvati. Smjer je gledano odavde.</summary>
    public async Task CreateSyncAsync(string peerId, string folder, SyncDirection direction, bool deletes, CancellationToken ct = default)
    {
        if (CheckSyncFolder(folder) is { } problem) throw new PeerException(problem);
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Settings.Find(peerId) is null || _directory.Find(peerId) is not { Status: PeerStatus.Online } peer) throw new PeerException("Drugo računalo nije na mreži.");

        var config = new SyncFolder(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), Path.GetFileName(folder), peerId, folder, direction, deletes);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        using var client = Connect(peer);
        try
        {
            await client.PostAsync("/api/sync/invite", new SyncInviteDto(config.Id, config.Name, direction, deletes), linked.Token, OfferTimeout + ShortCall);
        }
        catch (PeerException e) when (e.Code == "404")
        {
            throw new PeerException($"{peer.Name} ima stariju verziju LocalSharea. Ažuriraj ga pa pokušaj ponovno.");
        }
        catch (PeerException e) when (e.Code == ErrorCodes.Rejected)
        {
            throw new PeerException($"{peer.Name}: sinkronizacija je odbijena.");
        }
        AddSync(config);
    }

    private void AddSync(SyncFolder config)
    {
        new SyncTree(config.Folder, config.Id).Initialize();
        Settings.AddSync(config);
        StartSync(config);
        SyncsChanged?.Invoke();
    }

    public void PauseSync(string id, bool paused)
    {
        Settings.UpdateSync(id, s => s with { Paused = paused });
        if (_syncs.TryGetValue(id, out var session)) session.OnConfigChanged();
        SyncsChanged?.Invoke();
    }

    /// <summary>Prekida sinkronizaciju. Datoteke ostaju na oba računala.</summary>
    public async Task RemoveSyncAsync(string id)
    {
        if (Settings.FindSync(id) is not { } config) return;
        Settings.RemoveSync(id);
        SyncsChanged?.Invoke();
        if (_syncs.TryRemove(id, out var session))
        {
            session.OnConfigChanged();
            await session.StopAsync(forget: true);
            session.Dispose();
        }
        if (config.Ended || _directory.Find(config.PeerId) is not { } peer) return;
        try
        {
            using var client = Connect(peer);
            await client.PostAsync($"/api/sync/{id}/stop", new { }, CancellationToken.None, TimeSpan.FromSeconds(5));
        }
        catch (PeerException) { } // saznat će kad se sljedeći put javi
    }

    private async Task StopSyncsAsync()
    {
        await Task.WhenAll(_syncs.Values.Select(s => s.StopAsync(forget: false)));
        foreach (var s in _syncs.Values) s.Dispose();
    }

    // ---------- Zahtjevi s drugog računala ----------

    private void MapSync(WebApplication app)
    {
        app.MapPost("/api/sync/invite", OnSyncInvite);
        app.MapPost("/api/sync/{id}/begin", (HttpContext ctx, string id) => Reply(FindSync(ctx, id) is { } s ? s.Begin() : ErrorCodes.Gone));
        app.MapPost("/api/sync/{id}/check", async (HttpContext ctx, string id, SyncCheckDto dto) =>
        {
            if (FindSync(ctx, id) is not { } s) return Error(ErrorCodes.Gone);
            var (error, reply) = await s.CheckAsync(dto, ctx.RequestAborted);
            return error is null ? Results.Json(reply) : Error(error);
        });
        app.MapPut("/api/sync/{id}/file/{number:int}", OnSyncFile);
        app.MapPost("/api/sync/{id}/delete", async (HttpContext ctx, string id, SyncDeleteDto dto) =>
        {
            if (FindSync(ctx, id) is not { } s) return Error(ErrorCodes.Gone);
            var (error, reply) = await s.DeleteAsync(dto, ctx.RequestAborted);
            return error is null ? Results.Json(reply) : Error(error);
        });
        app.MapPost("/api/sync/{id}/end", async (HttpContext ctx, string id) =>
        {
            if (FindSync(ctx, id) is { } s) await s.EndAsync(ctx.RequestAborted);
            return Results.Json(new { });
        });
        app.MapPost("/api/sync/{id}/stop", (HttpContext ctx, string id) =>
        {
            if (FindSync(ctx, id) is { } s)
            {
                Settings.UpdateSync(id, c => c with { Ended = true });
                s.OnConfigChanged();
                SyncsChanged?.Invoke();
            }
            return Results.Json(new { });
        });
    }

    private static IResult Reply(string? error) => error is null ? Results.Json(new { }) : Error(error);

    private SyncSession? FindSync(HttpContext ctx, string id) =>
        Settings.FindSync(id) is { } c && c.PeerId == PeerOf(ctx) && _syncs.TryGetValue(id, out var s) ? s : null;

    private async Task<IResult> OnSyncInvite(HttpContext ctx, SyncInviteDto dto)
    {
        var peerId = PeerOf(ctx);
        if (Settings.Find(peerId) is not { } device) return Error(ErrorCodes.NotPaired, 403);
        if (dto.Id is not { Length: 32 } || !dto.Id.All(char.IsAsciiHexDigitLower) || !Enum.IsDefined(dto.Direction) || Settings.FindSync(dto.Id) is not null)
            return Error(ErrorCodes.BadRequest, 400);
        lock (_offering) if (!_offering.Add(peerId)) return Error(ErrorCodes.Busy);
        var invite = new SyncInvite(peerId, device.Name, dto);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _stop.Token);
            SyncInvited?.Invoke(invite);
            if (await invite.Decision.WaitAsync(OfferTimeout, linked.Token) is not { } folder) return Error(ErrorCodes.Rejected);
            if (Settings.Find(peerId) is null) return Error(ErrorCodes.NotPaired, 403);
            if (CheckSyncFolder(folder) is not null) return Error(ErrorCodes.CannotWrite);
            AddSync(new SyncFolder(dto.Id, invite.Name, peerId, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), invite.Direction, dto.Deletes));
            return Results.Json(new { });
        }
        catch (TimeoutException) { return Error(ErrorCodes.NoAnswer); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Error(ErrorCodes.CannotWrite); }
        finally
        {
            invite.Reject();
            lock (_offering) _offering.Remove(peerId);
        }
    }

    private async Task<IResult> OnSyncFile(HttpContext ctx, string id, int number)
    {
        if (FindSync(ctx, id) is not { } session) return Error(ErrorCodes.Gone);
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
        try
        {
            return Reply(await session.ReceiveAsync(number, ctx.Request.ContentLength, ctx.Request.Body, ctx.RequestAborted));
        }
        catch (Exception e) when (e is OperationCanceledException or ConnectionLostException) { return Error(ErrorCodes.Gone); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Error(FreeSpace(Settings.FindSync(id)?.Folder ?? "") is < 1_000_000 || (e.HResult & 0xFFFF) is 112 or 39 ? ErrorCodes.NoSpace : ErrorCodes.CannotWrite);
        }
    }
}
