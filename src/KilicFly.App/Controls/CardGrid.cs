using System.Windows;
using System.Windows.Controls;

namespace KilicFly.App.Controls;

/// <summary>Equal-width cards that fill the row: as many columns as fit at <see cref="MinItemWidth"/>. Cards in a row share its height.</summary>
public sealed class CardGrid : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(
        nameof(MinItemWidth), typeof(double), typeof(CardGrid), new FrameworkPropertyMetadata(320.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(CardGrid), new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }

    private (int Columns, double ItemWidth) Columns(double width)
    {
        if (double.IsInfinity(width)) return (Math.Max(1, InternalChildren.Count), MinItemWidth);
        var n = Math.Max(1, (int)((width + Gap) / (MinItemWidth + Gap)));
        return (n, Math.Max(0, (width - (n - 1) * Gap) / n));
    }

    private double RowHeight(int start, int columns)
    {
        double h = 0;
        for (var i = start; i < Math.Min(start + columns, InternalChildren.Count); i++) h = Math.Max(h, InternalChildren[i].DesiredSize.Height);
        return h;
    }

    protected override Size MeasureOverride(Size available)
    {
        var (n, w) = Columns(available.Width);
        foreach (UIElement c in InternalChildren) c.Measure(new Size(w, double.PositiveInfinity));
        double height = 0;
        for (var i = 0; i < InternalChildren.Count; i += n) height += RowHeight(i, n) + (i > 0 ? Gap : 0);
        return new Size(double.IsInfinity(available.Width) ? n * w + (n - 1) * Gap : available.Width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (n, w) = Columns(final.Width);
        double y = 0;
        for (var i = 0; i < InternalChildren.Count; i += n)
        {
            var h = RowHeight(i, n);
            for (var c = 0; c < n && i + c < InternalChildren.Count; c++)
                InternalChildren[i + c].Arrange(new Rect(c * (w + Gap), y, w, h));
            y += h + Gap;
        }
        return final;
    }
}
