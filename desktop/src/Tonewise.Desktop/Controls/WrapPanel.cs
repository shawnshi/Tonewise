using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Tonewise.Desktop.Controls;

/// <summary>
/// Lightweight wrapping panel with HorizontalSpacing and VerticalSpacing for narrow-width toolbars and settings rows.
/// Avoids pulling in CommunityToolkit solely for WrapPanel.
/// </summary>
public sealed class WrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty =
        DependencyProperty.Register(
            nameof(HorizontalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0d, OnSpacingChanged));

    public static readonly DependencyProperty VerticalSpacingProperty =
        DependencyProperty.Register(
            nameof(VerticalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0d, OnSpacingChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double hSpace = HorizontalSpacing;
        double vSpace = VerticalSpacing;
        double maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;

        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;
        bool hasLineItem = false;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(new Size(maxWidth, availableSize.Height));
            Size desired = child.DesiredSize;

            double needed = hasLineItem ? lineWidth + hSpace + desired.Width : desired.Width;
            if (hasLineItem && needed > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vSpace;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth = needed;
                lineHeight = Math.Max(lineHeight, desired.Height);
                hasLineItem = true;
            }
        }

        if (hasLineItem)
        {
            totalWidth = Math.Max(totalWidth, lineWidth);
            totalHeight += lineHeight;
        }

        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double hSpace = HorizontalSpacing;
        double vSpace = VerticalSpacing;
        double maxWidth = finalSize.Width > 0 ? finalSize.Width : double.MaxValue;

        var lineItems = new List<UIElement>(Children.Count);
        double x = 0;
        double y = 0;
        double lineHeight = 0;

        void FlushLine()
        {
            double curX = 0;
            for (int i = 0; i < lineItems.Count; i++)
            {
                UIElement item = lineItems[i];
                Size sz = item.DesiredSize;
                double offsetY = Math.Max(0, (lineHeight - sz.Height) * 0.5);
                item.Arrange(new Rect(curX, y + offsetY, sz.Width, sz.Height));
                curX += sz.Width + hSpace;
            }
            y += lineHeight + vSpace;
            lineItems.Clear();
            x = 0;
            lineHeight = 0;
        }

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            Size sz = child.DesiredSize;
            double needed = lineItems.Count > 0 ? x + hSpace + sz.Width : sz.Width;
            if (lineItems.Count > 0 && needed > maxWidth)
            {
                FlushLine();
                lineItems.Add(child);
                x = sz.Width;
                lineHeight = sz.Height;
            }
            else
            {
                if (lineItems.Count > 0) x += hSpace;
                x += sz.Width;
                lineHeight = Math.Max(lineHeight, sz.Height);
                lineItems.Add(child);
            }
        }

        if (lineItems.Count > 0)
        {
            FlushLine();
            y -= vSpace;
        }

        return new Size(finalSize.Width, Math.Max(0, y));
    }
}
