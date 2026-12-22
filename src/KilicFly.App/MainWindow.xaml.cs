using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KilicFly.App.ViewModels;

namespace KilicFly.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // Smaller screens: open no bigger than the space above the taskbar.
        Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width));
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height));
        if (DataContext is MainViewModel vm) MapView.Map = vm.MapView.Map;
        Closed += (_, _) => (DataContext as MainViewModel)?.Dispose();
    }

    // The tables inside a scrolling page (Company, Finance, Career) catch the mouse wheel themselves and barely
    // move anything, so the page scrolls itself. A wheel inside an open dropdown is left alone.
    private void PageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => ScrollPage(sender, e);

    internal static void ScrollPage(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || e.OriginalSource is not System.Windows.Media.Visual v || !sv.IsAncestorOf(v)) return;
        sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void AiAircraft_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Only react to the pilot's own pick, not to the list being filled.
        if (sender is ComboBox { DataContext: Data.AiPilotRow pilot, SelectedValue: long id } box &&
            (box.IsDropDownOpen || box.IsKeyboardFocusWithin) && DataContext is MainViewModel vm)
            vm.AssignAircraft(pilot, id);
    }

    // Panning or zooming by hand stops the map from re-centring on the aircraft until "Follow aircraft".
    private void MapView_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.MapView.FollowAircraft = false;
    }
}
