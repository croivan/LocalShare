using Avalonia;
using Avalonia.Controls;

namespace LocalShare.App.Views;

/// <summary>Jednako široki stupci, a svaki red visok koliko mu treba.</summary>
public sealed class DeviceGrid : Panel
{
    public static readonly StyledProperty<int> ColumnsProperty = AvaloniaProperty.Register<DeviceGrid, int>(nameof(Columns), 1);
    static DeviceGrid() => AffectsMeasure<DeviceGrid>(ColumnsProperty);
    public int Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }

    protected override Size MeasureOverride(Size available)
    {
        foreach (var c in Children) c.Measure(new Size(available.Width / Columns, double.PositiveInfinity));
        return new Size(available.Width, Children.Chunk(Columns).Sum(row => row.Max(c => c.DesiredSize.Height)));
    }

    protected override Size ArrangeOverride(Size final)
    {
        double y = 0, width = final.Width / Columns;
        foreach (var row in Children.Chunk(Columns))
        {
            var height = row.Max(c => c.DesiredSize.Height);
            for (var i = 0; i < row.Length; i++) row[i].Arrange(new Rect(i * width, y, width, height));
            y += height;
        }
        return final;
    }
}
