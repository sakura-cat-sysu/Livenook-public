using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Livenook.App;

// A uniform grid would give every keyword the width of the longest one.
public sealed partial class KeywordWrapPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) => LayoutKeywords(availableSize.Width, false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutKeywords(finalSize.Width, true);
        return finalSize;
    }

    private Size LayoutKeywords(double width, bool arrange)
    {
        double x = 0, y = 0, rowHeight = 0, usedWidth = 0;
        foreach (var child in Children)
        {
            if (!arrange)
            {
                child.Measure(new Size(width, double.PositiveInfinity));
            }

            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                y += rowHeight;
                x = rowHeight = 0;
            }

            if (arrange)
            {
                child.Arrange(new Rect(x, y, size.Width, size.Height));
            }

            x += size.Width;
            usedWidth = Math.Max(usedWidth, x);
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return new Size(usedWidth, y + rowHeight);
    }
}
