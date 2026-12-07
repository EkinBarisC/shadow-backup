using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Foundation;

namespace ShadowBackup.App.Views;

/// <summary>
/// Lays its children out left to right and starts a new line when the next one does not fit, so a row of fields or
/// buttons stays whole in a narrow window, in a long translation and at large text sizes. Each child is as wide as it
/// wants (at most the panel's width) and as tall as its line, where its vertical alignment places it.
/// </summary>
public sealed partial class WrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(0d, OnLayoutChanged));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(0d, OnLayoutChanged));

    /// <summary>The space between two children on a line.</summary>
    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    /// <summary>The space between two lines.</summary>
    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        var lines = Lines(availableSize.Width);
        var width = lines.Count == 0 ? 0 : lines.Max(line => line.Width);
        var height = lines.Sum(line => line.Height) + (VerticalSpacing * Math.Max(0, lines.Count - 1));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0d;
        foreach (var line in Lines(finalSize.Width))
        {
            var x = 0d;
            foreach (var child in line.Children)
            {
                var width = Math.Min(child.DesiredSize.Width, finalSize.Width);
                child.Arrange(new Rect(x, y, width, line.Height));
                x += width + HorizontalSpacing;
            }

            y += line.Height + VerticalSpacing;
        }

        foreach (var child in Children.Where(child => child.Visibility != Visibility.Visible))
        {
            child.Arrange(new Rect(0, 0, 0, 0));
        }

        return finalSize;
    }

    /// <summary>The visible children, line by line, as measured: a line ends where the next child would not fit in <paramref name="width"/>.</summary>
    private List<Line> Lines(double width)
    {
        var lines = new List<Line>();
        Line? current = null;
        foreach (var child in Children.Where(child => child.Visibility == Visibility.Visible))
        {
            var size = child.DesiredSize;
            var childWidth = Math.Min(size.Width, width);
            if (current is null || current.Width + HorizontalSpacing + childWidth > width)
            {
                current = new Line();
                lines.Add(current);
            }
            else
            {
                current.Width += HorizontalSpacing;
            }

            current.Children.Add(child);
            current.Width += childWidth;
            current.Height = Math.Max(current.Height, size.Height);
        }

        return lines;
    }

    private static void OnLayoutChanged(DependencyObject panel, DependencyPropertyChangedEventArgs e) => ((WrapPanel)panel).InvalidateMeasure();

    private sealed class Line
    {
        public List<UIElement> Children { get; } = [];

        public double Width { get; set; }

        public double Height { get; set; }
    }
}
