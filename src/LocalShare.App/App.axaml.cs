using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using LocalShare.App.ViewModels;
using LocalShare.App.Views;
using LocalShare.Core;

namespace LocalShare.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Prozor se smije sakriti, a program raditi dalje; gasi se tek kad to izričito zatražimo.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new MainWindow(new LocalShareNode(new NodeOptions { DataDir = Program.DataDir, InstallDir = Path.GetDirectoryName(Updater.Target), Releases = Updater.Repository }));
            window.Finished += () => desktop.Shutdown(); // Cmd+Q i gašenje računala prvo prolaze kroz MainWindow.OnClosing
            AddTrayIcon(window);
            if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                activatable.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) window.DemandAttention(); }; // klik na ikonu u Docku
            Predecessor.TakeOverAutostart();
            Autostart.Repair();

            if (Program.StartHidden) _ = window.StartAsync();
            else desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void AddTrayIcon(MainWindow window)
    {
        var open = new NativeMenuItem("Otvori LocalShare");
        open.Click += (_, _) => window.DemandAttention();
        var quit = new NativeMenuItem("Zatvori LocalShare");
        quit.Click += (_, _) => window.RequestQuit();
        var update = new NativeMenuItem("Ažuriraj…") { IsVisible = false };
        update.Click += (_, _) => window.DemandAttention();
        var model = (MainViewModel)window.DataContext!;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.UpdateVersion)) return;
            update.IsVisible = model.HasUpdate;
            update.Header = $"Ažuriraj na {model.UpdateVersion}…";
        };
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LocalShare/Assets/localshare.ico"))),
            ToolTipText = "LocalShare",
            Menu = [open, update, new NativeMenuItemSeparator(), quit],
        };
        tray.Clicked += (_, _) => window.DemandAttention();
        TrayIcon.SetIcons(this, [tray]);
    }
}
