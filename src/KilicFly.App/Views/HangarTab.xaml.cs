using System.Windows.Controls;
using System.Windows.Input;

namespace KilicFly.App.Views;

public partial class HangarTab : UserControl
{
    public HangarTab() => InitializeComponent();

    // The license list would keep the mouse wheel to itself; the page scrolls instead.
    private void Page_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => MainWindow.ScrollPage(sender, e);
}
