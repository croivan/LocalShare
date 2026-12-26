using Avalonia;
using Avalonia.Controls;

namespace LocalShare.App.Views;

public partial class ActivityList : UserControl
{
    public static readonly StyledProperty<string> HeadingProperty = AvaloniaProperty.Register<ActivityList, string>(nameof(Heading), "");
    public string Heading { get => GetValue(HeadingProperty); set => SetValue(HeadingProperty, value); }
    public ActivityList() => InitializeComponent();
}
