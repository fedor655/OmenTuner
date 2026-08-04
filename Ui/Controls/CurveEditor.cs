using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OmenTuner.Control;

namespace OmenTuner.Ui.Controls;

/// <summary>
/// Interactive temperature → fan-speed curve.
/// Drag a point to move it, double-click empty space to add one, right-click to delete.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private const double TempMin = 30;
    private const double TempMax = 100;
    private const double PadLeft = 40;
    private const double PadRight = 12;
    private const double PadTop = 12;
    private const double PadBottom = 26;
    private const double GrabRadius = 12;

    private static readonly Typeface Face = new("Segoe UI");

    private CurvePoint? _dragging;
    private int _hoverIndex = -1;

    public FanCurve Curve { get; set; } = new();

    /// <summary>Live temperature, drawn as a vertical marker. Null hides it.</summary>
    public double? CurrentTemp { get; set; }

    public Brush LineBrush { get; set; } = Brushes.OrangeRed;
    public Brush AreaBrush { get; set; } = new SolidColorBrush(Color.FromArgb(38, 255, 90, 60));
    public Brush GridBrush { get; set; } = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
    public Brush LabelBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0xA0));
    public Brush PointBrush { get; set; } = Brushes.White;
    public Brush MarkerBrush { get; set; } = new SolidColorBrush(Color.FromArgb(150, 120, 200, 255));

    public event Action? CurveChanged;

    public CurveEditor()
    {
        Focusable = true;
        ClipToBounds = true;
        AreaBrush.Freeze();
        GridBrush.Freeze();
        LabelBrush.Freeze();
        MarkerBrush.Freeze();
    }

    // ------------------------------------------------------------- geometry

    private double PlotWidth => Math.Max(1, ActualWidth - PadLeft - PadRight);
    private double PlotHeight => Math.Max(1, ActualHeight - PadTop - PadBottom);

    private double ToX(double temp) => PadLeft + (temp - TempMin) / (TempMax - TempMin) * PlotWidth;
    private double ToY(double percent) => PadTop + (1 - percent / 100.0) * PlotHeight;
    private double ToTemp(double x) => TempMin + (x - PadLeft) / PlotWidth * (TempMax - TempMin);
    private double ToPercent(double y) => (1 - (y - PadTop) / PlotHeight) * 100.0;

    // -------------------------------------------------------------- drawing

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var gridPen = new Pen(GridBrush, 1);
        gridPen.Freeze();

        // Horizontal grid: fan percentage.
        for (int p = 0; p <= 100; p += 25)
        {
            double y = Math.Round(ToY(p)) + 0.5;
            dc.DrawLine(gridPen, new Point(PadLeft, y), new Point(w - PadRight, y));
            DrawText(dc, $"{p}%", new Point(4, y - 8), 10.5, LabelBrush);
        }

        // Vertical grid: temperature.
        for (double t = TempMin; t <= TempMax; t += 10)
        {
            double x = Math.Round(ToX(t)) + 0.5;
            dc.DrawLine(gridPen, new Point(x, PadTop), new Point(x, h - PadBottom));
            DrawText(dc, $"{t:0}°", new Point(x - 10, h - PadBottom + 5), 10.5, LabelBrush);
        }

        var pts = Curve.Points.OrderBy(p => p.TempC).ToList();
        if (pts.Count == 0) return;

        // The curve is flat outside the first and last points, so extend it to both edges.
        var path = new List<Point> { new(PadLeft, ToY(pts[0].Percent)) };
        path.AddRange(pts.Select(p => new Point(ToX(p.TempC), ToY(p.Percent))));
        path.Add(new Point(w - PadRight, ToY(pts[^1].Percent)));

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(path[0].X, h - PadBottom), true, true);
            foreach (var p in path) ctx.LineTo(p, false, false);
            ctx.LineTo(new Point(path[^1].X, h - PadBottom), false, false);
        }
        area.Freeze();
        dc.DrawGeometry(AreaBrush, null, area);

        var pen = new Pen(LineBrush, 2.2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(path[0], false, false);
            for (int i = 1; i < path.Count; i++) ctx.LineTo(path[i], true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, pen, line);

        // Live temperature marker.
        if (CurrentTemp is { } temp && temp >= TempMin && temp <= TempMax)
        {
            double x = ToX(temp);
            var markerPen = new Pen(MarkerBrush, 1.4) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) };
            markerPen.Freeze();
            dc.DrawLine(markerPen, new Point(x, PadTop), new Point(x, h - PadBottom));

            double y = ToY(Curve.Evaluate((float)temp));
            dc.DrawEllipse(MarkerBrush, null, new Point(x, y), 4.5, 4.5);
        }

        // Handles.
        var outline = new Pen(LineBrush, 2);
        outline.Freeze();
        for (int i = 0; i < pts.Count; i++)
        {
            var c = new Point(ToX(pts[i].TempC), ToY(pts[i].Percent));
            double r = i == _hoverIndex || ReferenceEquals(pts[i], _dragging) ? 6.5 : 4.8;
            dc.DrawEllipse(PointBrush, outline, c, r, r);
        }

        if (_dragging is not null)
        {
            var c = new Point(ToX(_dragging.TempC), ToY(_dragging.Percent));
            DrawText(dc, $"{_dragging.TempC}° → {_dragging.Percent}%",
                     new Point(Math.Min(c.X + 10, w - 90), c.Y - 20), 11.5, Brushes.White);
        }
    }

    private static void DrawText(DrawingContext dc, string text, Point at, double size, Brush brush)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                   Face, size, brush, 96);
        dc.DrawText(ft, at);
    }

    // ---------------------------------------------------------- interaction

    private int FindPointIndex(Point mouse)
    {
        var pts = Curve.Points.OrderBy(p => p.TempC).ToList();
        for (int i = 0; i < pts.Count; i++)
        {
            var c = new Point(ToX(pts[i].TempC), ToY(pts[i].Percent));
            if ((c - mouse).Length <= GrabRadius) return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();

        var mouse = e.GetPosition(this);
        var ordered = Curve.Points.OrderBy(p => p.TempC).ToList();
        int index = FindPointIndex(mouse);

        if (index >= 0)
        {
            _dragging = ordered[index];
            CaptureMouse();
        }
        else if (e.ClickCount == 2 && mouse.X > PadLeft && mouse.X < ActualWidth - PadRight)
        {
            var added = new CurvePoint(
                (int)Math.Round(Math.Clamp(ToTemp(mouse.X), TempMin, TempMax)),
                (int)Math.Round(Math.Clamp(ToPercent(mouse.Y), 0, 100)));

            Curve.Points.Add(added);
            Curve.Points = Curve.Points.OrderBy(p => p.TempC).ToList();
            _dragging = added;
            CaptureMouse();
            Raise();
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var mouse = e.GetPosition(this);

        if (_dragging is null)
        {
            int hover = FindPointIndex(mouse);
            Cursor = hover >= 0 ? Cursors.SizeAll : Cursors.Cross;
            if (hover != _hoverIndex)
            {
                _hoverIndex = hover;
                InvalidateVisual();
            }
            return;
        }

        // Keep the dragged point between its neighbours so the curve stays monotonic in X.
        var ordered = Curve.Points.OrderBy(p => p.TempC).ToList();
        int i = ordered.IndexOf(_dragging);
        double lower = i > 0 ? ordered[i - 1].TempC + 1 : TempMin;
        double upper = i < ordered.Count - 1 ? ordered[i + 1].TempC - 1 : TempMax;

        _dragging.TempC = (int)Math.Round(Math.Clamp(ToTemp(mouse.X), lower, Math.Max(lower, upper)));
        _dragging.Percent = (int)Math.Round(Math.Clamp(ToPercent(mouse.Y), 0, 100));

        InvalidateVisual();
        Raise();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging is not null)
        {
            _dragging = null;
            ReleaseMouseCapture();
            InvalidateVisual();
            Raise();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);

        int index = FindPointIndex(e.GetPosition(this));
        if (index >= 0 && Curve.Points.Count > 2)
        {
            var ordered = Curve.Points.OrderBy(p => p.TempC).ToList();
            Curve.Points.Remove(ordered[index]);
            InvalidateVisual();
            Raise();
        }
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverIndex = -1;
        InvalidateVisual();
    }

    private void Raise() => CurveChanged?.Invoke();
}
