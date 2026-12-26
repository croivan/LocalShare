using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LocalShare.App.ViewModels;

namespace LocalShare.App.Views;

/// <summary>
/// Povlačenje datoteka radi u cijelom prozoru: dok su datoteke iznad njega, prikazuje se polje za svako dostupno računalo.
/// </summary>
internal sealed class DropLayer
{
    private readonly MainViewModel _model;
    private readonly DispatcherTimer _leave;

    public DropLayer(Window window, MainViewModel model)
    {
        _model = model;
        // Izlazak se javlja i pri prelasku s jednog polja na drugo, pa pričekamo hoće li odmah stići novi ulazak.
        _leave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _leave.Tick += (_, _) => End();
        DragDrop.SetAllowDrop(window, true);
        window.AddHandler(DragDrop.DragEnterEvent, OnOver);
        window.AddHandler(DragDrop.DragOverEvent, OnOver);
        window.AddHandler(DragDrop.DragLeaveEvent, (_, _) => _leave.Start());
        window.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnOver(object? sender, DragEventArgs e)
    {
        _leave.Stop();
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        if (_model.HasOverlay || !e.DataTransfer.Contains(DataFormat.File)) return;
        _model.BeginDrop();
        var target = Target(e);
        foreach (var d in _model.DropTargets) d.IsDropTarget = d == target;
        if (target is not null) e.DragEffects = DragDropEffects.Copy;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = _model.IsDropping ? Target(e) : null;
        End();
        if (target is null) return;
        var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count == 0) _model.Tell("To se ne može poslati. Prvo spremi na disk, pa povuci odande.");
        else _ = target.DropAsync(paths);
    }

    /// <summary>Polje pod mišem; ako je dostupno samo jedno računalo, cijeli prozor je njegovo.</summary>
    private DeviceViewModel? Target(DragEventArgs e) => _model.DropTargets is [var only] ? only
        : (e.Source as StyledElement)?.DataContext is DeviceViewModel d && _model.DropTargets.Contains(d) ? d : null;

    private void End()
    {
        _leave.Stop();
        _model.EndDrop();
    }
}
