using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LocalShare.App.ViewModels;
using LocalShare.Core;

namespace LocalShare.App.Views;

public partial class MainWindow : Window, IShell
{
    private readonly LocalShareNode _node;
    private readonly MainViewModel _model;
    private bool _closing;

    // Samo za alate za dizajn.
    public MainWindow() : this(new LocalShareNode(new NodeOptions { DataDir = Path.Combine(Path.GetTempPath(), "localshare-dizajn") })) { }

    public MainWindow(LocalShareNode node)
    {
        _node = node;
        InitializeComponent();
        DataContext = _model = new MainViewModel(node, this);
        if (Program.Profile.Length > 0) Title += $" ({Program.Profile})";
        SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(DemandAttention);
        _ = new DropLayer(this, _model);
        Opened += async (_, _) => await StartAsync();
        Closing += OnClosing;
    }

    private Task? _start;

    /// <summary>Pokreće mrežu. Radi i bez prozora, kad se program pokreće zajedno s računalom.</summary>
    public Task StartAsync() => _start ??= StartCoreAsync();

    private async Task StartCoreAsync()
    {
        await _model.StartAsync();
        if (_node.Port > 0 && Program.DataDir.Length > 0 && Updater.OnStarted(_node.Version) is { } message) _model.Tell(message);
    }

    /// <summary>Program je ugasio sve svoje i smije završiti.</summary>
    public event Action? Finished;

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing) return;
        if (e.CloseReason == WindowCloseReason.OSShutdown)
        {
            // Gašenje računala ne zaustavljamo; samo uredno zatvorimo što stignemo.
            _closing = true;
            try { Task.Run(async () => await _node.DisposeAsync()).Wait(TimeSpan.FromSeconds(3)); }
            catch (AggregateException error) { Program.Log(error); }
            return;
        }
        e.Cancel = true;
        if (e.CloseReason == WindowCloseReason.WindowClosing && _model.RunsInBackground) Hide();
        else RequestQuit();
    }

    /// <summary>Pravo gašenje: iz izbornika kod sata ili kad rad u pozadini nije uključen.</summary>
    public void RequestQuit()
    {
        if (_model.HasActiveTransfers)
        {
            DemandAttention();
            _model.AskQuit(() => _ = QuitAsync());
        }
        else _ = QuitAsync();
    }

    private async Task QuitAsync()
    {
        if (_closing) return;
        _closing = true;
        Hide();
        try { await Task.Run(async () => await _node.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(6)); }
        catch (Exception e) { Program.Log(e); }
        Close();
        Finished?.Invoke();
    }

    /// <summary>Samo za testove: umjesto prave zamjene programa.</summary>
    internal Action<UpdatePackage>? InstallInstead { get; init; }
    public bool CanUpdate => Updater.Target is not null || InstallInstead is not null;

    public async Task<Func<Task>> PrepareUpdateAsync(UpdatePackage package)
    {
        if (InstallInstead is { } instead) return () => { instead(package); return Task.CompletedTask; };
        var target = Updater.Target!;
        var prepared = await Task.Run(() => Updater.PrepareAsync(package, target));
        return async () =>
        {
            await Task.Run(() => Updater.LaunchAsync(prepared, target));
            _ = QuitAsync();
        };
    }

    public bool CanAutostart => LocalShare.App.Autostart.IsAvailable;
    public bool Autostart { get => LocalShare.App.Autostart.IsEnabled; set => LocalShare.App.Autostart.Set(value); }

    public async Task<IReadOnlyList<string>> PickFilesAsync() =>
        LocalPaths(await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Što želiš poslati?", AllowMultiple = true }));

    public async Task<IReadOnlyList<string>> PickFoldersAsync(string title) =>
        LocalPaths(await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title }));

    private static List<string> LocalPaths(IEnumerable<IStorageItem> items) => [.. items.Select(i => i.TryGetLocalPath()).OfType<string>()];

    /// <summary>Mapu otvara, a datoteku samo označi u njoj. Primljena datoteka se nikad ne pokreće.</summary>
    public void Reveal(string path)
    {
        var isFolder = Directory.Exists(path);
        if (!isFolder && !File.Exists(path)) (path, isFolder) = (Path.GetDirectoryName(path)!, true);
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", isFolder ? $"\"{path}\"" : $"/select,\"{path}\""))?.Dispose();
            else
                Process.Start("open", isFolder ? [path] : ["-R", path]).Dispose();
        }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
    }

    public void OpenMacPrivacy()
    {
        try { Process.Start("open", ["x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork"]).Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
    }

    public void OpenWeb(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
    }

    public void DemandAttention()
    {
        if (_closing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
