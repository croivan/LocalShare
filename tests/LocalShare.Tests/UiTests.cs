using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.VisualTree;
using LocalShare.App.ViewModels;
using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.Tests;

/// <summary>
/// Dva prava prozora bez zaslona: uparivanje, slanje i primanje klikovima na gumbe.
/// Ako je postavljena varijabla LOCALSHARE_SLIKE, usput sprema slike sučelja u tu mapu.
/// </summary>
public sealed class UiTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Fact]
    public async Task CijeliTokKrozSučelje()
    {
        var dir = Path.Combine(Path.GetTempPath(), "localshare-ui-" + Guid.NewGuid().ToString("N"));
        using var session = HeadlessUnitTestSession.StartNew(typeof(UiTests));
        try
        {
            await session.Dispatch(async () => { await RunAsync(dir); return true; }, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task RunAsync(string dir)
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        LocalShareNode Node(string name)
        {
            var node = new LocalShareNode(new NodeOptions { DataDir = Path.Combine(dir, name, "p"), DefaultReceiveFolder = Path.Combine(dir, name, "primljeno"), PreferredPort = 0, LoopbackOnly = true, InstallDir = Path.Combine(dir, name), UpdateKey = Convert.ToBase64String(publisher.ExportSubjectPublicKeyInfo()) });
            node.Settings.DeviceName = name;
            return node;
        }
        await using var na = Node("Ured");
        await using var nb = Node("Dnevni boravak");
        UpdatePackage? installed = null;
        var a = new MainWindow(na) { InstallInstead = p => installed = p };
        var b = new MainWindow(nb);
        a.Show();
        b.Show();
        await WaitAsync(() => na.Port > 0 && nb.Port > 0);
        await Task.Delay(500);
        Shot(a, "1-prazno");

        // Ručno dodavanje: prvo greška, pa ispravna adresa.
        Click(a, "Dodaj po IP adresi");
        var manual = (ManualViewModel)Model(a).Overlay!;
        manual.Address = "bla";
        Click(a, "Dodaj");
        await WaitAsync(() => manual.Error is not null);
        Shot(a, "2-ip-adresa");
        manual.Address = $"127.0.0.1:{nb.Port}";
        Click(a, "Dodaj");
        await WaitAsync(() => Model(a).Overlay is null && Model(a).Devices is [{ IsOnline: true }]);
        await WaitAsync(() => Model(b).Devices is [{ IsOnline: true }]); // B je saznao za A bez ikakvog unosa
        Shot(a, "3-neupareno");
        Assert.Contains(Model(a).Attention, i => i.ActionText == "Upari"); // uz to može stajati i upozorenje o vatrozidu

        Click(a, "Upari");
        await WaitAsync(() => Model(a).Overlay is PairingViewModel && Model(b).Overlay is PairingViewModel);
        Assert.Equal(((PairingViewModel)Model(a).Overlay!).Code, ((PairingViewModel)Model(b).Overlay!).Code);
        Shot(b, "4-kod");
        Click(a, "Da, isti je");
        Click(b, "Da, isti je");
        await WaitAsync(() => !Model(a).HasOverlay && !Model(b).HasOverlay && Model(a).Devices[0].CanSend && Model(b).Devices[0].CanSend);
        Assert.Null(Model(a).Notice);

        var photo = Path.Combine(dir, "fotografija.jpg");
        File.WriteAllBytes(photo, new byte[3_400_000]);
        await DragOntoDeviceAsync(a, photo);
        await WaitAsync(() => Model(b).Overlay is OfferViewModel);
        Shot(b, "5-ponuda");
        ((OfferViewModel)Model(b).Overlay!).Always = true;
        Click(b, "Prihvati");
        await WaitAsync(() => Model(a).Transfers is [{ IsActive: false }] && Model(b).Transfers is [{ IsActive: false }]);
        await WaitAsync(() => Model(b).Recent.Items is [HistoryViewModel { CanOpen: true }]);
        Assert.StartsWith("Od: Ured  ·  1\u00A0datoteka", Model(b).Recent.Items[0].Meta);
        Assert.StartsWith("Danas u", Model(b).LastTransferSummary);
        Assert.True(File.Exists(Path.Combine(dir, "Dnevni boravak", "primljeno", "fotografija.jpg")));
        Assert.True(nb.Settings.Find(na.Id)!.AutoAccept);

        // Velika datoteka stiže bez pitanja; prekid s primateljeve strane.
        var big = Path.Combine(dir, "video.mp4");
        using (var f = File.Create(big)) f.SetLength(3L << 30);
        await Model(a).SendToAnyAsync([big]); // samo jedno računalo, pa se ne pita kome
        await WaitAsync(() => Model(a).Transfers[0].Percent > 1 && Model(a).Transfers[0].Note?.Contains("/s") == true);
        Shot(a, "6-slanje");
        a.Close();
        Assert.IsType<QuitViewModel>(Model(a).Overlay); // ne gasi se usred prijenosa bez pitanja
        Shot(a, "7-zatvaranje");
        Click(a, "Nastavi prijenos");
        Click(b, "Prekini");
        await WaitAsync(() => !Model(a).Transfers[0].IsActive);
        Assert.True(Model(a).Transfers[0].IsFailed);
        await WaitAsync(() => Model(a).Recent.Items is [{ IsFailed: true }, { IsFailed: false }]);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Shot(a, "8-tamno");
        Click(a, "Postavke");
        Shot(a, "9-postavke");
        Model(a).CloseDialog();
        Click(a, "Pomoć");
        Shot(a, "9b-pomoc");
        Click(a, "U redu");
        Click(a, "Računala");
        Shot(a, "9c-racunala-tamno");

        // Sinkronizacija mape: postavi na A, prihvati na B.
        var folderA = Path.Combine(dir, "Projekti");
        var folderB = Path.Combine(dir, "Kod kuće");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);
        File.WriteAllText(Path.Combine(folderA, "ponuda.txt"), "1");
        File.WriteAllText(Path.Combine(folderB, "ponuda.txt"), "drugačija");
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        Shot(a, "9d-racunala");
        Click(a, "Sinkronizacija");
        Shot(a, "9e-bez-mapa");
        Click(a, "Nova sinkronizacija");
        var setup = (SyncSetupViewModel)Model(a).Overlay!;
        Click(a, "Postavi");
        Assert.Equal("Odaberi mapu.", setup.Error);
        setup.SetFolder(folderA);
        Shot(a, "10-nova-sinkronizacija");
        Click(a, "Postavi");
        await WaitAsync(() => Model(b).Overlay is SyncInviteViewModel);
        ((SyncInviteViewModel)Model(b).Overlay!).SetFolder(folderB);
        Shot(b, "11-poziv");
        Click(b, "Sinkroniziraj");
        await WaitAsync(() => !Model(a).HasOverlay && !Model(b).HasOverlay);
        await WaitAsync(() => Directory.GetFiles(folderA, "ponuda*").Length == 2 && Directory.GetFiles(folderB, "ponuda*").Length == 2);
        await WaitAsync(() => Model(a).Syncs[0].Status.StartsWith("Sve je usklađeno") && Model(b).Syncs[0].Status.StartsWith("Sve je usklađeno"));
        Shot(a, "12-mape-a");
        await WaitAsync(() => new[] { a, b }.Any(w => Model(w).Attention.Any(i => i.ActionText == "Pogledaj")));
        var clash = Model(a).Syncs[0].Notices is not null ? a : b; // sukob vidi ono računalo koje je primilo tuđu verziju
        Click(clash, "Pregled");
        Shot(clash, "12b-sukob");
        Click(clash, "Pogledaj");
        Assert.True(Model(clash).IsSyncs);
        Shot(b, "13-mape-b");
        Click(a, "Prijenosi");
        Assert.Equal(2, Model(a).TransferList.Items.Count);
        Shot(a, "13b-prijenosi");
        Click(a, "Pregled");
        Assert.Contains(Model(a).Recent.Items, i => i.Kind == ActivityKind.SyncedOut);
        Shot(a, "13c-pregled");
        (a.Width, a.Height) = (a.MinWidth, a.MinHeight);
        Shot(a, "13d-najmanji");
        (a.Width, a.Height) = (1140, 740);

        // Zatvaranje prozora sada samo sakrije program; sinkronizacija ide dalje.
        a.Close();
        Assert.False(a.IsVisible);
        File.WriteAllText(Path.Combine(folderA, "u-pozadini.txt"), "2");
        await WaitAsync(() => File.Exists(Path.Combine(folderB, "u-pozadini.txt")));
        a.DemandAttention();
        Assert.True(a.IsVisible);

        // B dobije paket nove verzije; A ga ponudi, jednim klikom preuzme i preda na zamjenu.
        var payload = Path.Combine(dir, "izdanje.bin");
        File.WriteAllBytes(payload, RandomNumberGenerator.GetBytes(5_000_000));
        UpdatePackage.Create(Path.Combine(dir, "Dnevni boravak", UpdatePackage.FileName), new Version(9, 1, 0), [(UpdatePackage.CurrentRid, payload)], publisher);
        await WaitAsync(() => Model(a).HasUpdate, 40);
        Assert.Contains("Dnevni boravak", Model(a).UpdateStatus);
        Assert.False(Model(b).HasUpdate); // B iz razvojne mape nema što zamijeniti
        Shot(a, "14-nova-verzija");
        Click(a, "Ažuriraj");
        await WaitAsync(() => installed is not null || Model(a).Notice is not null);
        Assert.Null(Model(a).Notice);
        Assert.Equal(new Version(9, 1, 0), installed!.Version);
        Click(a, "Kasnije");
        Assert.False(Model(a).HasUpdate);

        // Čišćenje prijenosa ne dira povijest sinkronizacije, a zapis ostaje i nakon ponovnog pokretanja.
        Click(a, "Prijenosi");
        Click(a, "Očisti");
        await WaitAsync(() => Model(a).TransferList.IsEmpty && !Model(a).Recent.IsEmpty);
        Assert.All(new ActivityLog(Path.Combine(dir, "Ured", "p")).Entries, e => Assert.True(e.IsSync));
        Assert.NotEmpty(new ActivityLog(Path.Combine(dir, "Dnevni boravak", "p")).Entries);

        // S dva uparena računala gumb na vrhu pita kome.
        await using var nc = Node("Prijenosnik");
        var c = new MainWindow(nc);
        c.Show();
        await WaitAsync(() => nc.Port > 0);
        await Model(a).AddManualAsync($"127.0.0.1:{nc.Port}");
        await WaitAsync(() => Model(a).Devices.Any(d => d is { Name: "Prijenosnik", CanPair: true }));
        Click(a, "Pregled");
        Click(a, "Upari");
        await WaitAsync(() => Model(a).Overlay is PairingViewModel && Model(c).Overlay is PairingViewModel);
        Click(a, "Da, isti je");
        Click(c, "Da, isti je");
        await WaitAsync(() => !Model(a).HasOverlay && Model(a).Devices.Count(d => d.CanSend) == 2);
        await Model(a).SendToAnyAsync([photo]);
        Assert.IsType<ChooseDeviceViewModel>(Model(a).Overlay);
        Shot(a, "15-kome");
        Click(a, "Prijenosnik");
        await WaitAsync(() => Model(c).Overlay is OfferViewModel);
        Assert.False(Model(a).HasOverlay);
        Click(c, "Prihvati");
        await WaitAsync(() => Model(a).TransferList.Items is [HistoryViewModel { Entry.PeerName: "Prijenosnik", IsFailed: false }]);
    }

    private static MainViewModel Model(Window w) => (MainViewModel)w.DataContext!;

    private static void Click(Window w, string text)
    {
        w.UpdateLayout();
        var button = Assert.Single(w.GetVisualDescendants().OfType<Button>(), b => (Equals(b.Content, text) || Avalonia.Automation.AutomationProperties.GetName(b) == text || b.Content is StackPanel s && s.Children.OfType<TextBlock>().Any(t => t.Text == text)) && b.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled, $"Gumb „{text}” je onemogućen.");
        // Pravi klik mišem, da se otkrije i ako je gumb nečim prekriven.
        var p = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), w)!.Value;
        w.MouseDown(p, Avalonia.Input.MouseButton.Left);
        w.MouseUp(p, Avalonia.Input.MouseButton.Left);
    }

    private static async Task DragOntoDeviceAsync(Window w, string path)
    {
        w.UpdateLayout();
        // Bilo gdje u prozoru, npr. iznad popisa prijenosa.
        var p = new Point(w.Bounds.Width - 100, w.Bounds.Height - 60);
        var file = await w.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(file!));
        w.DragDrop(p, RawDragEventType.DragEnter, data, DragDropEffects.Copy);
        w.DragDrop(p, RawDragEventType.DragOver, data, DragDropEffects.Copy);
        Assert.True(Model(w).IsDropping);
        Assert.True(Model(w).Devices[0].IsDropTarget);
        Shot(w, "4b-povlačenje");

        // Odustajanje: datoteke izađu iz prozora, polje nestane i ništa se ne šalje.
        w.DragDrop(p, RawDragEventType.DragLeave, data, DragDropEffects.Copy);
        await WaitAsync(() => !Model(w).IsDropping);
        Assert.Empty(Model(w).Transfers);

        w.DragDrop(p, RawDragEventType.DragEnter, data, DragDropEffects.Copy);
        w.DragDrop(p, RawDragEventType.Drop, data, DragDropEffects.Copy);
        Assert.False(Model(w).IsDropping);
        Assert.False(Model(w).Devices[0].IsDropTarget);
    }

    private static async Task WaitAsync(Func<bool> condition, int seconds = 20)
    {
        for (var i = 0; i < seconds * 50 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "Sučelje nije došlo u očekivano stanje.");
    }

    private static void Shot(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("LOCALSHARE_SLIKE") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
