using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace UCut.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    /// <summary>The style tiles must not swallow the mouse wheel: the page scrolls on.</summary>
    private void PassWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not UIElement element)
        {
            return;
        }

        e.Handled = true;
        var parent = VisualTreeHelperParent(element);
        parent?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = sender });
    }

    private static UIElement? VisualTreeHelperParent(DependencyObject child) => System.Windows.Media.VisualTreeHelper.GetParent(child) as UIElement;
}
