using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace RowPeek;

/// A toolbar line: actions on the left, status on the right. When the line is too narrow it gives way in steps
/// instead of letting the two sides overlap: first the text labels of icon buttons hide (icons and tooltips stay),
/// then the optional parts hide in the order given, then the shrinkable text is trimmed with an ellipsis, and only
/// then is the left side clipped. The row owns the visibility of the optional parts: nothing else should set it.
internal sealed class ToolbarRow : Panel
{
    private const double Gap = 8;
    public const double MinShrink = 60;
    private readonly Control left, right;
    private readonly Control[] optional;
    private readonly TextBlock? shrink;
    private readonly double shrinkWidth;

    public ToolbarRow(Control left, Control right, TextBlock? shrink = null, params Control[] optional)
    {
        this.left = left;
        this.right = right;
        this.optional = optional;
        this.shrink = shrink;
        shrinkWidth = shrink?.MaxWidth ?? double.PositiveInfinity;
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        left.ClipToBounds = true;
        Children.Add(left);
        Children.Add(right);
    }

    /// 0 shows everything, 1 hides button labels (class "squeezed"), 1 + n also hides the first n optional parts.
    internal int Step { get; private set; }

    protected override Size MeasureOverride(Size available)
    {
        double width = available.Width;
        for (int step = 0; ; step++)
        {
            Apply(step);
            double need = Need();
            if (need <= width || step == optional.Length + 1)
            {
                if (need > width && shrink != null)
                {
                    // DesiredSize includes the margin, MaxWidth does not.
                    double text = shrink.DesiredSize.Width - shrink.Margin.Left - shrink.Margin.Right;
                    shrink.MaxWidth = Math.Max(MinShrink, text - (need - width));
                    left.InvalidateMeasure();
                    left.Measure(Size.Infinity);
                }
                return new Size(Math.Min(need, width), Math.Max(left.DesiredSize.Height, right.DesiredSize.Height));
            }
        }
    }

    private double Need()
    {
        if (shrink != null) shrink.MaxWidth = shrinkWidth;
        // Labels and optional parts may have just changed deep inside: measure both sides afresh.
        foreach (var c in new[] { left, right }.SelectMany(side => side.GetSelfAndVisualDescendants()).OfType<Layoutable>()) c.InvalidateMeasure();
        left.Measure(Size.Infinity);
        right.Measure(Size.Infinity);
        double r = right.DesiredSize.Width;
        return left.DesiredSize.Width + (r > 0 ? Gap + r : 0);
    }

    private void Apply(int step)
    {
        Step = step;
        Classes.Set("squeezed", step >= 1);
        for (int i = 0; i < optional.Length; i++) optional[i].IsVisible = step < i + 2;
    }

    protected override Size ArrangeOverride(Size final)
    {
        double r = right.DesiredSize.Width;
        right.Arrange(new Rect(Math.Max(0, final.Width - r), 0, r, final.Height));
        double room = Math.Max(0, final.Width - (r > 0 ? r + Gap : 0));
        left.Arrange(new Rect(0, 0, Math.Min(left.DesiredSize.Width, room), final.Height));
        return final;
    }
}
