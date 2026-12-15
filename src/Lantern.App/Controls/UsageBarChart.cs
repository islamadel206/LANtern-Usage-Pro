using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Lantern.Core.Usage;

namespace Lantern.App.Controls;

/// <summary>Stacked daily bars: download on the bottom, upload on top.</summary>
public sealed class UsageBarChart : FrameworkElement
{
    public static readonly DependencyProperty DaysProperty =
        DependencyProperty.Register(
            nameof(Days),
            typeof(IReadOnlyList<DailyUsage>),
            typeof(UsageBarChart),
            new FrameworkPropertyMetadata(
                Array.Empty<DailyUsage>(),
                FrameworkPropertyMetadataOptions.AffectsRender));

    private const double LeftPadding = 64;
    private const double TopPadding = 12;
    private const double RightPadding = 10;
    private const double BottomPadding = 26;

    public UsageBarChart()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
    }

    public IReadOnlyList<DailyUsage> Days
    {
        get => (IReadOnlyList<DailyUsage>)GetValue(DaysProperty);
        set => SetValue(DaysProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var plotWidth = ActualWidth - LeftPadding - RightPadding;
        var plotHeight = ActualHeight - TopPadding - BottomPadding;
        var days = Days;
        if (plotWidth <= 10 || plotHeight <= 10 || days is null || days.Count == 0)
        {
            return;
        }

        var secondary = GetBrush("SecondaryText", Color.FromRgb(168, 144, 149));
        var border = GetBrush("Border", Color.FromRgb(43, 34, 38));
        var download = GetBrush("DownloadAccent", Color.FromRgb(215, 44, 67));
        var upload = GetBrush("UploadAccent", Color.FromRgb(155, 102, 112));
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var max = Math.Max(1L, days.Max(day => day.TotalBytes));
        var axisMax = NiceCeiling(max);
        var borderPen = new Pen(border, 1);
        for (var step = 0; step <= 4; step++)
        {
            var y = TopPadding + (plotHeight * step / 4);
            drawingContext.DrawLine(
                borderPen,
                new Point(LeftPadding, y),
                new Point(LeftPadding + plotWidth, y));
            var label = new FormattedText(
                UsageUnits.Format(axisMax - (axisMax * step / 4)),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                10,
                secondary,
                pixelsPerDip);
            drawingContext.DrawText(label, new Point(4, y - 7));
        }

        var slot = plotWidth / days.Count;
        var barWidth = Math.Max(2, slot * 0.68);
        var labelEvery = Math.Max(1, (int)Math.Ceiling(days.Count / 8D));
        for (var index = 0; index < days.Count; index++)
        {
            var day = days[index];
            var x = LeftPadding + (slot * index) + ((slot - barWidth) / 2);
            var downloadHeight = plotHeight * day.DownloadBytes / axisMax;
            var uploadHeight = plotHeight * day.UploadBytes / axisMax;
            var bottom = TopPadding + plotHeight;
            if (downloadHeight > 0)
            {
                drawingContext.DrawRectangle(
                    download,
                    null,
                    new Rect(x, bottom - downloadHeight, barWidth, downloadHeight));
            }

            if (uploadHeight > 0)
            {
                drawingContext.DrawRectangle(
                    upload,
                    null,
                    new Rect(x, bottom - downloadHeight - uploadHeight, barWidth, uploadHeight));
            }

            if (index % labelEvery == 0 || index == days.Count - 1)
            {
                var text = new FormattedText(
                    day.Date.ToString("d/M", CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    10,
                    secondary,
                    pixelsPerDip);
                drawingContext.DrawText(text, new Point(x - 2, bottom + 6));
            }
        }
    }

    private static long NiceCeiling(long value)
    {
        // Round the top of the axis up to 1, 2 or 5 times a power of ten so labels stay readable.
        var magnitude = 1D;
        while (magnitude * 10 <= value)
        {
            magnitude *= 10;
        }

        foreach (var factor in new[] { 1D, 2D, 5D, 10D })
        {
            var candidate = magnitude * factor;
            if (candidate >= value)
            {
                return (long)candidate;
            }
        }

        return (long)(magnitude * 10);
    }

    private Brush GetBrush(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}
