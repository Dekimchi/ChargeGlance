using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

// Actions that the windows ask TrayApp to perform.
internal sealed class AppCommands
{
    internal Action<int> SetRate, SetThreshold;
    internal Action<bool> SetAutoStart;
    internal Func<bool> AutoStart;
    internal Action Refresh, SwitchCells, Changed;
    internal Action<string> Open; // device key, or null for the main page
}

// Summary near the tray icon: one line per device, no controls. A click opens the device page.
internal sealed class FlyoutWindow : Window
{
    // Percentage over a short bar. A device with two batteries has two of these.
    private sealed class Meter
    {
        private readonly TextBlock percent = Ui.Text("", 15, "Text", true);
        private readonly ChargeBar bar = new ChargeBar(4);
        internal readonly StackPanel Root;

        internal Meter(BatteryRow row, bool labelled)
        {
            var icon = new VectorIcon(row.Glyph, 15) { Visibility = labelled ? Visibility.Visible : Visibility.Collapsed, Brush = Ui.Brush("Muted") };
            percent.HorizontalAlignment = HorizontalAlignment.Right;
            Root = Ui.Stack(Ui.Columns(GridLength.Auto, Ui.Star).Put(icon, 0).Put(percent, 1), Ui.Margin(bar, 0, 5, 0, 0));
            Root.Width = 60;
            Root.VerticalAlignment = VerticalAlignment.Center;
        }

        internal void Update(BatteryRow row)
        {
            percent.Text = row.PercentText;
            percent.Foreground = Ui.Solid(row.Color);
            bar.Set(row.Percent, row.Color, row.Charging);
            // A disconnected device shows a remembered value: a bar would look like a live reading.
            bar.Visibility = row.Connected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private sealed class DeviceLine
    {
        private readonly VectorIcon icon = new VectorIcon("", 22);
        private readonly TextBlock name = Ui.Text("", 13.5, "Text", true), status = Ui.Text("", 12, "Muted");
        private readonly List<Meter> meters = new List<Meter>();
        internal readonly Border Root;

        internal DeviceLine(List<BatteryRow> batteries)
        {
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            StackPanel right = Ui.Line();
            foreach (BatteryRow battery in batteries)
            {
                var meter = new Meter(battery, batteries.Count > 1);
                meters.Add(meter);
                right.Children.Add(Ui.Margin(meter.Root, 14, 0, 0, 0));
            }
            StackPanel text = Ui.Stack(name, Ui.Margin(status, 0, 1, 0, 0));
            text.VerticalAlignment = VerticalAlignment.Center;
            Root = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 0, 10, 0), Height = 54,
                Child = Ui.Columns(new GridLength(34), Ui.Star, GridLength.Auto).Put(icon, 0).Put(text, 1).Put(right, 2) };
            Root.MouseEnter += delegate { Root.Background = Ui.Brush("Card"); };
            Root.MouseLeave += delegate { Root.Background = Brushes.Transparent; };
            Update(batteries);
        }

        internal void Update(List<BatteryRow> batteries)
        {
            BatteryRow main = batteries[0];
            icon.Data = main.Glyph;
            icon.Brush = Ui.Brush(main.Connected ? "Text" : "Muted");
            name.Text = main.Name;
            name.Foreground = Ui.Brush(main.Connected ? "Text" : "Muted");
            Ui.ShowStatus(status, main, batteries.Count > 1 ? batteries[1] : null);
            for (int i = 0; i < meters.Count; i++) meters[i].Update(batteries[i]);
        }
    }

    private readonly StackPanel lines = new StackPanel();
    private readonly Dictionary<string, DeviceLine> views = new Dictionary<string, DeviceLine>();
    private readonly AppCommands commands;
    private readonly IntPtr handle;
    private string order = "-";
    private System.Drawing.Rectangle anchor;

    internal FlyoutWindow(AppCommands appCommands)
    {
        commands = appCommands;
        Ui.Prepare(this);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "ChargeGlance";
        Cursor = Cursors.Hand;
        Content = new Border { BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(1), Padding = new Thickness(7), Child = lines };
        SizeChanged += delegate { Place(); };
        handle = new WindowInteropHelper(this).EnsureHandle();
        SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80); // no activation, no Alt+Tab
    }

    internal void Update(AppState state)
    {
        var list = state.Devices.Select(d => state.RowsOf(d).ToList())
            .OrderBy(rows => rows.Any(r => r.Connected) ? 0 : 1).ToList();
        string next = string.Join("|", list.Select(rows => rows[0].Key));
        if (next == order)
        {
            foreach (var rows in list) views[rows[0].Key].Update(rows);
            return;
        }
        order = next;
        lines.Children.Clear();
        views.Clear();
        foreach (var rows in list)
        {
            string key = rows[0].Key;
            var line = new DeviceLine(rows);
            line.Root.MouseLeftButtonUp += delegate { commands.Open(key); };
            views[key] = line;
            lines.Children.Add(line.Root);
        }
        if (list.Count > 0) return;
        TextBlock empty = Ui.Margin(Ui.Paragraph("Устройства ещё не добавлены. Нажмите, чтобы выбрать, что отслеживать."), 10, 8, 10, 8);
        empty.MouseLeftButtonUp += delegate { commands.Open(null); };
        lines.Children.Add(empty);
    }

    internal void ShowNear(System.Drawing.Rectangle icon)
    {
        anchor = icon;
        if (!IsVisible) Show();
        Place();
    }

    private void Place()
    {
        if (anchor.IsEmpty || ActualHeight == 0) return;
        Matrix scale = HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        System.Drawing.Rectangle area = System.Windows.Forms.Screen.FromRectangle(anchor).WorkingArea;
        Point min = scale.Transform(new Point(area.Left, area.Top)), max = scale.Transform(new Point(area.Right, area.Bottom));
        Point top = scale.Transform(new Point(anchor.Left + anchor.Width / 2.0, anchor.Top));
        // 12 px is the distance Windows 11 keeps for its own tray panels.
        double left = Math.Max(min.X + 12, Math.Min(max.X - ActualWidth - 12, top.X - ActualWidth / 2));
        double y = Math.Min(top.Y, max.Y) - ActualHeight - 12;
        if (y < min.Y + 12) y = Math.Min(max.Y - ActualHeight - 12, scale.Transform(new Point(0, anchor.Bottom)).Y + 12); // taskbar at the top
        if (Math.Abs(Left - left) > 0.5 || double.IsNaN(Left)) Left = left;
        if (Math.Abs(Top - y) > 0.5 || double.IsNaN(Top)) Top = y;
    }

    internal bool Covers(System.Drawing.Point point)
    {
        NativeRect r;
        return IsVisible && GetWindowRect(handle, out r) && point.X >= r.Left && point.X < r.Right && point.Y >= r.Top && point.Y < r.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);
}
