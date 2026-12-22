using System.Windows;
using System.Windows.Controls;

namespace KilicFly.App.Views;

public partial class JobBoardTab : UserControl
{
    public JobBoardTab() => InitializeComponent();

    // In a low window, with the flight bar open, the details scroll so the map keeps some height.
    private void LeftSide_SizeChanged(object sender, SizeChangedEventArgs e) => Details.MaxHeight = Math.Max(120, e.NewSize.Height - 160);
}
