using System.Windows;
using System.Windows.Media;

namespace OmenTuner.Ui.Controls;

/// <summary>Lightweight rolling line graph drawn directly with a DrawingContext.</summary>
public sealed class Sparkline : FrameworkElement
{
    private double?[] _values = Array.Empty<double?>();
    private double _min;
    private double _max = 100;

    public Brush LineBrush { get; set; } = Brushes.DodgerBlue;
    public Brush? AreaBrush { get; set; }
    public Brush GridBrush { get; set; } = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
    public Brush LabelBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0xA0));
    public double LineThickness { get; set; } = 1.7;
    public string? Unit { get; set; }

    /// <summary>Number of samples the horizontal axis spans, so a partly-filled buffer still scrolls.</summary>
    public int WindowSize { get; set; } = 240;

    public Sparkline()
    {
        GridBrush.Freeze();
        LabelBrush.Freeze();
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    public void SetData(double?[] values, double min, double max)
    {
        _values = values;
        _min = min;
        _max = max > min ? max : min + 1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        // Transparent hit area keeps layout stable when there is no data yet.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var gridPen = new Pen(GridBrush, 1);
        gridPen.Freeze();
        for (int i = 1; i < 4; i++)
        {
            double y = Math.Round(h * i / 4.0) + 0.5;
            dc.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        if (_values.Length < 2) return;

        int window = Math.Max(WindowSize, _values.Length);
        double stepX = w / (window - 1);
        double offsetX = w - (_values.Length - 1) * stepX;

        double Y(double v) => h - (v - _min) / (_max - _min) * h;

        var segments = new List<List<Point>>();
        List<Point>? current = null;

        for (int i = 0; i < _values.Length; i++)
        {
            var v = _values[i];
            if (v is null)
            {
                current = null;
                continue;
            }

            var p = new Point(offsetX + i * stepX, Math.Clamp(Y(v.Value), -2, h + 2));
            if (current is null)
            {
                current = new List<Point>();
                segments.Add(current);
            }
            current.Add(p);
        }

        var linePen = new Pen(LineBrush, LineThickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        linePen.Freeze();

        foreach (var seg in segments)
        {
            if (seg.Count < 2) continue;

            if (AreaBrush is not null)
            {
                var area = new StreamGeometry();
                using (var ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(seg[0].X, h), isFilled: true, isClosed: true);
                    ctx.LineTo(seg[0], false, false);
                    for (int i = 1; i < seg.Count; i++) ctx.LineTo(seg[i], true, false);
                    ctx.LineTo(new Point(seg[^1].X, h), false, false);
                }
                area.Freeze();
                dc.DrawGeometry(AreaBrush, null, area);
            }

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(seg[0], isFilled: false, isClosed: false);
                for (int i = 1; i < seg.Count; i++) ctx.LineTo(seg[i], true, true);
            }
            line.Freeze();
            dc.DrawGeometry(null, linePen, line);
        }

        // Dot on the most recent sample.
        var last = segments.LastOrDefault()?.LastOrDefault();
        if (last is { } tip)
            dc.DrawEllipse(LineBrush, null, tip, 2.6, 2.6);
    }
}
