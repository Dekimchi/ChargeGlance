using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

internal sealed class ChartSeries
{
    internal string Name;
    internal Color Color;
    internal List<DevicePoint> Points = new List<DevicePoint>();
}

internal sealed class HistoryChart : FrameworkElement
{
    internal static readonly Color Line = Color.FromRgb(54, 197, 206);
    private static readonly Typeface Face = new Typeface("Segoe UI");
    private List<ChartSeries> series = new List<ChartSeries>();
    private List<KeyValuePair<DateTime, string>> marks = new List<KeyValuePair<DateTime, string>>();
    private DateTime from, until;
    private Rect plot;
    private double cursor = -1;

    internal HistoryChart()
    {
        Height = 240;
        ClipToBounds = true;
        System.Windows.Automation.AutomationProperties.SetName(this, "История заряда в процентах");
    }

    internal static List<ChartSeries> ForAm(HistoryReport data)
    {
        var mouse = new ChartSeries { Name = "Мышь", Color = Line };
        var spare = new ChartSeries { Name = "Запасной", Color = Color.FromRgb(158, 151, 240) };
        bool mouseGap = true, spareGap = true;
        foreach (HistoryPoint p in data.Points)
        {
            mouseGap |= p.Break || p.MouseBreak;
            spareGap |= p.Break || p.DockBreak;
            if (p.Mouse.HasValue) { mouse.Points.Add(new DevicePoint { At = p.At, Percent = p.Mouse.Value, Break = mouseGap }); mouseGap = false; }
            else mouseGap = true;
            if (p.Dock.HasValue) { spare.Points.Add(new DevicePoint { At = p.At, Percent = p.Dock.Value, Break = spareGap }); spareGap = false; }
            else spareGap = true;
        }
        return new List<ChartSeries> { spare, mouse };
    }

    internal void Set(List<ChartSeries> lines, List<KeyValuePair<DateTime, string>> events, DateTime end, int hours)
    {
        until = end;
        from = end.AddHours(-hours);
        series = lines.Select(s => new ChartSeries { Name = s.Name, Color = s.Color,
            Points = s.Points.Where(p => p.At >= from && p.At <= until).OrderBy(p => p.At).ToList() }).ToList();
        marks = events.Where(m => m.Key >= from && m.Key <= until).ToList();
        InvalidateVisual();
    }

    private double X(DateTime t) { return plot.Left + plot.Width * (t - from).TotalSeconds / (until - from).TotalSeconds; }
    private double Y(int percent) { return plot.Bottom - plot.Height * percent / 100.0; }

    private static FormattedText Label(string text, Brush brush, double size = 11.5)
    {
#pragma warning disable 618
        return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, brush);
#pragma warning restore 618
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // hit testing
        if (until <= from || ActualWidth < 160 || ActualHeight < 90) return;
        plot = new Rect(44, 12, ActualWidth - 60, ActualHeight - 42);
        Brush muted = Ui.Brush("Muted");
        var grid = new Pen(Ui.Brush("Line"), 1);
        for (int i = 0; i <= 100; i += 25)
        {
            double y = Math.Round(Y(i)) + 0.5;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            FormattedText text = Label(i + "%", muted);
            dc.DrawText(text, new Point(plot.Left - text.Width - 8, y - text.Height / 2));
        }
        int steps = Math.Max(2, Math.Min(6, (int)(plot.Width / 120)));
        string format = (until - from).TotalDays > 1 ? "dd.MM" : "HH:mm";
        for (int i = 0; i <= steps; i++)
        {
            DateTime t = from.AddTicks((until - from).Ticks * i / steps);
            FormattedText text = Label(t.ToLocalTime().ToString(format), muted);
            double x = Math.Min(ActualWidth - text.Width, Math.Max(0, X(t) - text.Width / 2));
            dc.DrawText(text, new Point(x, plot.Bottom + 8));
        }
        if (series.All(s => s.Points.Count == 0))
        {
            FormattedText text = Label("За этот период измерений нет", muted, 13);
            dc.DrawText(text, new Point(plot.Left + (plot.Width - text.Width) / 2, plot.Top + (plot.Height - text.Height) / 2));
            return;
        }
        var dashed = new Pen(Ui.Solid(Color.FromRgb(88, 104, 111)), 1) { DashStyle = DashStyles.Dot };
        foreach (var mark in marks) dc.DrawLine(dashed, new Point(X(mark.Key), plot.Top), new Point(X(mark.Key), plot.Bottom));
        foreach (ChartSeries s in series) DrawSeries(dc, s);
        if (cursor >= plot.Left && cursor <= plot.Right) DrawCursor(dc);
    }

    private void DrawSeries(DrawingContext dc, ChartSeries s)
    {
        var pen = new Pen(Ui.Solid(s.Color), 2.2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var geometry = new StreamGeometry();
        using (StreamGeometryContext line = geometry.Open())
        {
            double lastX = -10;
            int lastPercent = -1;
            for (int i = 0; i < s.Points.Count; i++)
            {
                DevicePoint p = s.Points[i];
                var point = new Point(X(p.At), Y(p.Percent));
                bool start = i == 0 || p.Break, end = i == s.Points.Count - 1 || s.Points[i + 1].Break;
                if (start) line.BeginFigure(point, false, false);
                // Two weeks give thousands of points per series; skip those that do not change a pixel.
                else if (end || point.X - lastX >= 1 || p.Percent != lastPercent) line.LineTo(point, true, true);
                else continue;
                if (start && end) line.LineTo(new Point(point.X + 0.1, point.Y), true, true);
                lastX = point.X;
                lastPercent = p.Percent;
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private void DrawCursor(DrawingContext dc)
    {
        DateTime at = from.AddSeconds((cursor - plot.Left) / plot.Width * (until - from).TotalSeconds);
        var lines = new List<FormattedText>();
        foreach (ChartSeries s in series)
        {
            DevicePoint near = s.Points.OrderBy(p => Math.Abs((p.At - at).TotalSeconds)).FirstOrDefault();
            if (near == null || Math.Abs(X(near.At) - cursor) > 24) continue;
            if (lines.Count == 0) lines.Add(Label(near.At.ToLocalTime().ToString("dd.MM HH:mm"), Ui.Brush("Muted")));
            Brush brush = Ui.Solid(s.Color);
            dc.DrawEllipse(brush, null, new Point(X(near.At), Y(near.Percent)), 4, 4);
            lines.Add(Label((s.Name == null ? "" : s.Name + "  ") + near.Percent + "%", brush, 12.5));
        }
        foreach (var mark in marks.Where(m => Math.Abs(X(m.Key) - cursor) <= 5).Take(3)) lines.Add(Label(mark.Value, Ui.Brush("Text")));
        dc.DrawLine(new Pen(Ui.Solid(Color.FromRgb(120, 126, 140)), 1), new Point(cursor, plot.Top), new Point(cursor, plot.Bottom));
        if (lines.Count == 0) return;
        double width = lines.Max(l => l.Width) + 20, height = lines.Sum(l => l.Height + 2) + 14;
        double left = cursor + 12 + width > ActualWidth ? cursor - 12 - width : cursor + 12;
        dc.DrawRoundedRectangle(Ui.Brush("Raised"), new Pen(Ui.Brush("Hover"), 1), new Rect(left, plot.Top + 4, width, height), 7, 7);
        double y = plot.Top + 11;
        foreach (FormattedText l in lines) { dc.DrawText(l, new Point(left + 10, y)); y += l.Height + 2; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        cursor = Math.Round(e.GetPosition(this).X) + 0.5;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        cursor = -1;
        InvalidateVisual();
    }
}
