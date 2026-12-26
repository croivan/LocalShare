using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LocalShare.App.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>Datoteke se upravo povlače iznad prozora.</summary>
    [ObservableProperty] public partial bool IsDropping { get; private set; }
    public ObservableCollection<DeviceViewModel> DropTargets { get; } = [];
    public bool HasDropTargets => DropTargets.Count > 0;

    /// <summary>Popis se ne mijenja dok povlačenje traje, da polja ne bježe pod mišem.</summary>
    internal void BeginDrop()
    {
        if (IsDropping) return;
        DropTargets.Clear();
        foreach (var d in Devices.Where(d => d.IsOnline).OrderByDescending(d => d.IsTrusted)) DropTargets.Add(d);
        OnPropertyChanged(nameof(HasDropTargets));
        IsDropping = true;
    }

    internal void EndDrop()
    {
        foreach (var d in DropTargets) d.IsDropTarget = false;
        IsDropping = false;
    }
}
