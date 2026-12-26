using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace LocalShare.App.Views;

public enum IconKind { Computer, Folder, Settings, Drop, Send, Receive, Done, Failed, Sync, Add, Overview, Logo, Transfers, Help, Shield }

/// <summary>Ikona od crta u polju 24 × 24. Boju nasljeđuje od teksta.</summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<IconKind> KindProperty = AvaloniaProperty.Register<Icon, IconKind>(nameof(Kind));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<Icon>();

    static Icon() => AffectsRender<Icon>(KindProperty, ForegroundProperty);

    public IconKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    private static readonly Dictionary<IconKind, Geometry> Shapes = new Dictionary<IconKind, string>
    {
        [IconKind.Computer] = "M3,4 H21 V16 H3 Z M8,20 H16 M12,16 V20",
        [IconKind.Folder] = "M3,5.5 H9.5 L12,8.5 H21 V19 H3 Z",
        [IconKind.Settings] = "M4,7 H13 M19,7 H20 M16,4.5 V9.5 M13,7 H16 M4,17 H5 M11,17 H20 M8,14.5 V19.5 M8,17 H11",
        [IconKind.Drop] = "M12,3.5 V14.5 M7.5,10 L12,14.5 L16.5,10 M4,15 V20 H20 V15",
        [IconKind.Send] = "M12,19 V5 M6,11 L12,5 L18,11",
        [IconKind.Receive] = "M12,5 V19 M6,13 L12,19 L18,13",
        [IconKind.Done] = "M5,12.5 L10,17.5 L19,7",
        [IconKind.Failed] = "M6.5,6.5 L17.5,17.5 M17.5,6.5 L6.5,17.5",
        [IconKind.Sync] = "M4,9 H19 M15,5 L19,9 M20,15 H5 M9,19 L5,15",
        [IconKind.Add] = "M12,5 V19 M5,12 H19",
        [IconKind.Overview] = "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",
        [IconKind.Logo] = "M3.5,11 L12,3.5 L20.5,11 M5.8,9.5 V20 H18.2 V9.5 M12,10 V16.2 M9.4,13.6 L12,16.2 L14.6,13.6",
        [IconKind.Transfers] = "M8,19 V5 M4,9 L8,5 L12,9 M16,5 V19 M12,15 L16,19 L20,15",
        [IconKind.Help] = "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M9.3,9.4 A2.8,2.8 0 1 1 12,12.3 V13.6 M12,16.9 V17",
        [IconKind.Shield] = "M12,3 L20,6 V11.5 C20,16.5 16.5,19.7 12,21 C7.5,19.7 4,16.5 4,11.5 V6 Z M12,8 V12.5 M12,16 V16.1",
    }.ToDictionary(p => p.Key, p => (Geometry)Geometry.Parse(p.Value));

    public override void Render(DrawingContext context)
    {
        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24;
        if (scale <= 0) return;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawGeometry(null, new Pen(Foreground, 1.9, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Shapes[Kind]);
    }
}
