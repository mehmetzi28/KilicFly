using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace KilicFly.App.Views;

public partial class FlightCards : UserControl
{
    public FlightCards() => InitializeComponent();

    // Keyboard focus goes to a card when it opens, so Tab and Enter don't reach what it covers.
    private void Card_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement card)
            Dispatcher.InvokeAsync(() => card.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)), DispatcherPriority.Input);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not ViewModels.MainViewModel vm) return;
        vm.CloseCardCommand.Execute(null);
        vm.DismissResultCommand.Execute(null);
        e.Handled = true;
    }
}
