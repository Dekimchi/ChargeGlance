using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

// What the windows show. Built by TrayApp after every poll; the windows never read devices themselves.
internal sealed class AppState
{
    internal BatteryStatus Am = new BatteryStatus();
    internal List<TrackedDevice> Devices = new List<TrackedDevice>();
    internal bool RateBusy;
    internal TrackedDevice AmDevice { get { return Devices.FirstOrDefault(d => d.IsAm); } }

    internal List<BatteryRow> Rows() { return Devices.SelectMany(RowsOf).ToList(); }

    internal IEnumerable<BatteryRow> RowsOf(TrackedDevice d)
    {
        return d.IsAm ? new[] { BatteryRow.Mouse(d, Am), BatteryRow.Spare(d, Am) } : new[] { BatteryRow.From(d) };
    }

    // The battery on the tray icon: a chosen device or the lowest of the connected ones.
    internal BatteryRow Tray()
    {
        var rows = Rows().Where(r => !r.IsSpare).ToList();
        BatteryRow chosen = AppSettings.TrayDevice == AppSettings.LowestDevice ? null
            : rows.FirstOrDefault(r => r.Key == AppSettings.TrayDevice);
        return chosen ?? rows.Where(r => r.Connected && r.Percent.HasValue).OrderBy(r => r.Percent).FirstOrDefault() ?? rows.FirstOrDefault();
    }
}

internal enum Tone { Normal, Good, Warning }

internal sealed class BatteryRow
{
    internal string Key, Name, Status;
    internal string Note; // short addition to Status that deserves its own color
    internal string Glyph;
    internal int? Percent;
    internal bool Connected, Charging, Approximate, IsSpare;
    internal int Threshold;
    internal string TimeText;
    internal Tone Tone;

    internal string PercentText { get { return Percent.HasValue ? (Approximate ? "≈" : "") + Percent + "%" : "—"; } }
    internal Color Color { get { return Connected ? BatteryPalette.ForPercent(Percent) : BatteryPalette.Unknown; } }

    internal static BatteryRow Mouse(TrackedDevice d, BatteryStatus s)
    {
        var row = new BatteryRow { Key = d.Key, Name = d.Name, Glyph = Glyphs.For(DeviceKind.Mouse), Percent = s.MousePercent,
            Connected = s.LiveMouse, Threshold = AppSettings.SwapThreshold };
        if (!s.LiveMouse)
        {
            string last = ConnectionCache.FormatLastRead(s.LastMouseReadAt);
            row.Status = (s.Error ?? "нет связи") + (last == null ? "" : " · " + last);
        }
        else
        {
            row.Status = s.MouseRuntimeText ?? "на связи";
            if (s.SwapReady) row.Note = "можно менять";
        }
        return row;
    }

    internal static BatteryRow Spare(TrackedDevice d, BatteryStatus s)
    {
        var row = new BatteryRow { Key = d.Key + "/spare", Name = "Запасной в доке", Glyph = Glyphs.Spare, IsSpare = true,
            Percent = s.DockPercent, Connected = s.DeviceFound && s.Error == null && s.DockPercent.HasValue,
            Charging = s.DeviceFound && s.DockCharging, Approximate = s.DockEstimated, TimeText = s.DockChargeText };
        if (s.Error != null) row.Status = "нет данных";
        else if (s.DockUnconfirmed || s.DockEstimated) { row.Status = s.DockEstimated ? "оценка после замены" : "уточняется"; row.Tone = Tone.Warning; }
        else if (s.DockFull) { row.Status = "заряжен"; row.Tone = Tone.Good; }
        else if (s.DockCharging) row.Status = "зарядка" + (s.DockChargeText == null ? "" : " · " + s.DockChargeText);
        else row.Status = "не установлен";
        return row;
    }

    internal static BatteryRow From(TrackedDevice d)
    {
        var row = new BatteryRow { Key = d.Key, Name = d.Name, Glyph = Glyphs.For(d.Kind), Percent = d.Percent,
            Connected = d.Connected, Charging = d.IsCharging, Approximate = d.Approximate, Threshold = d.Threshold };
        if (!d.Connected)
        {
            string last = ConnectionCache.FormatLastRead(d.LastSeen);
            row.Status = "не подключено" + (last == null ? "" : " · " + last);
        }
        else if (d.Approximate && d.Percent.HasValue) row.Status = XboxBattery.Note(d.Percent.Value);
        else if (d.Charging == true)
        {
            row.Status = d.Percent >= 100 ? "заряжено" : "зарядка" + (d.MinutesToFull.HasValue ? " · " + RuntimeEstimator.Format(d.MinutesToFull.Value) : "");
            if (d.Percent >= 100) row.Tone = Tone.Good;
        }
        else row.Status = d.MinutesLeft.HasValue ? RuntimeEstimator.Format(d.MinutesLeft.Value) : "на связи";
        return row;
    }
}

internal static class BatteryPalette
{
    internal static readonly Color Unknown = Color.FromRgb(128, 143, 150);

    internal static Color ForPercent(int? percent)
    {
        if (!percent.HasValue) return Unknown;
        if (percent.Value <= 10) return Color.FromRgb(255, 87, 87);
        if (percent.Value <= 25) return Color.FromRgb(255, 149, 64);
        if (percent.Value <= 50) return Color.FromRgb(245, 197, 66);
        return Color.FromRgb(74, 210, 118);
    }
}

internal static class Ui
{
    private static ResourceDictionary theme;

    internal static ResourceDictionary Theme
    {
        get
        {
            if (theme == null)
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Theme.xaml"))
                    theme = (ResourceDictionary)XamlReader.Load(stream);
            return theme;
        }
    }

    internal static Brush Brush(string key) { return (Brush)Theme[key]; }
    internal static Style Style(string key) { return (Style)Theme[key]; }
    internal static Brush Solid(Color color) { var b = new SolidColorBrush(color); b.Freeze(); return b; }

    internal static Brush ToneBrush(Tone tone)
    {
        return tone == Tone.Good ? Solid(Color.FromRgb(74, 210, 118)) : tone == Tone.Warning ? Solid(Color.FromRgb(255, 170, 90)) : Brush("Muted");
    }

    internal static void Prepare(Window window)
    {
        window.Resources.MergedDictionaries.Add(Theme);
        window.Background = Brush("Bg");
        window.Foreground = Brush("Text");
        window.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        window.FontSize = 13.5;
        window.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        window.SourceInitialized += delegate
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            int on = 1, round = 2, caption = 0x1F1B16; // BGR of the side panel
            DwmSetWindowAttribute(handle, 20, ref on, 4);    // dark title bar
            DwmSetWindowAttribute(handle, 33, ref round, 4); // rounded corners, Windows 11
            DwmSetWindowAttribute(handle, 35, ref caption, 4);
        };
    }

    internal static TextBlock Text(string value, double size = 13.5, string brush = "Text", bool bold = false)
    {
        return new TextBlock { Text = value, FontSize = size, Foreground = Brush(brush), TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
    }

    internal static TextBlock Paragraph(string value, string brush = "Muted", double size = 13)
    {
        TextBlock text = Text(value, size, brush);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        text.LineHeight = size * 1.5;
        return text;
    }

    internal static VectorIcon Icon(string glyph, double size = 18, string brush = null)
    {
        var icon = new VectorIcon(glyph, size);
        if (brush != null) icon.Brush = Brush(brush);
        return icon;
    }

    // "spare" is given where the second battery has no line of its own.
    internal static void ShowStatus(TextBlock target, BatteryRow row, BatteryRow spare = null)
    {
        target.Inlines.Clear();
        target.Inlines.Add(new System.Windows.Documents.Run(row.Status) { Foreground = ToneBrush(row.Tone) });
        string note = row.Note;
        Brush brush = ToneBrush(Tone.Good);
        if (note == null && spare != null && spare.Charging && spare.TimeText != null && row.Connected)
        {
            note = "док " + spare.TimeText;
            brush = Brush("Muted");
        }
        if (note != null) target.Inlines.Add(new System.Windows.Documents.Run(" · " + note) { Foreground = brush });
        target.ToolTip = target.ActualWidth > 0 && note != null ? row.Status + " · " + note : row.Status;
    }

    internal static StackPanel Stack(params UIElement[] children) { return Fill(new StackPanel(), children); }
    internal static StackPanel Line(params UIElement[] children)
    {
        return Fill(new StackPanel { Orientation = Orientation.Horizontal }, children);
    }

    private static StackPanel Fill(StackPanel panel, UIElement[] children)
    {
        foreach (UIElement child in children) panel.Children.Add(child);
        return panel;
    }

    internal static T Margin<T>(T element, double left, double top, double right, double bottom) where T : FrameworkElement
    {
        element.Margin = new Thickness(left, top, right, bottom);
        return element;
    }

    internal static Button Button(string text, string glyph, Action action, string style = "Btn")
    {
        object content = text;
        if (glyph != null && text != null) content = Line(Icon(glyph, 16), Margin(new TextBlock { Text = text }, 7, 0, 0, 0));
        else if (glyph != null) content = Icon(glyph, 18);
        var button = new Button { Content = content, Style = Style(style) };
        button.Click += delegate { action(); };
        return button;
    }

    internal static CheckBox Switch(string text, string hint, bool value, Action<bool> changed)
    {
        StackPanel label = Stack(Text(text));
        if (hint != null) label.Children.Add(Margin(Paragraph(hint, "Muted", 12), 0, 2, 0, 0));
        var box = new CheckBox { Content = label, IsChecked = value, Style = Style("Switch"), Margin = new Thickness(0, 7, 0, 7) };
        System.Windows.Automation.AutomationProperties.SetName(box, text);
        box.Click += delegate { changed(box.IsChecked == true); };
        return box;
    }

    internal static Border Card(UIElement child)
    {
        return new Border { Background = Brush("Card"), CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 16, 18, 16), Child = child };
    }

    internal static Grid Columns(params GridLength[] widths)
    {
        var grid = new Grid();
        foreach (GridLength width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return grid;
    }

    internal static Grid Put(this Grid grid, UIElement child, int column, int row = 0)
    {
        Grid.SetColumn(child, column);
        Grid.SetRow(child, row);
        grid.Children.Add(child);
        return grid;
    }

    internal static readonly GridLength Star = new GridLength(1, GridUnitType.Star);

    internal static ImageSource Logo()
    {
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.png"))
            return stream == null ? null : BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

// A single choice shown as a row of buttons.
internal sealed class ChipRow : WrapPanel
{
    private static int groups;
    private readonly List<RadioButton> items = new List<RadioButton>();

    internal ChipRow(string[] labels, int selected, Action<int> picked)
    {
        string group = "chips" + groups++;
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var item = new RadioButton { Content = labels[i], GroupName = group, Style = Ui.Style("Chip"), IsChecked = i == selected };
            item.Click += delegate { picked(index); };
            items.Add(item);
            Children.Add(item);
        }
    }

    internal void Select(int index)
    {
        for (int i = 0; i < items.Count; i++) if (items[i].IsChecked != (i == index)) items[i].IsChecked = i == index;
    }

    internal int Selected { get { return items.FindIndex(i => i.IsChecked == true); } }
}

// Charge level. The charging highlight runs on its own clock, so data updates do not make it jump.
internal sealed class ChargeBar : Grid
{
    private readonly ColumnDefinition filled = new ColumnDefinition(), rest = new ColumnDefinition();
    private readonly Border fill;
    private readonly Rectangle shine;
    private readonly TranslateTransform offset = new TranslateTransform(-1, 0);
    private bool charging, running;

    internal ChargeBar(double height)
    {
        Height = height;
        ColumnDefinitions.Add(filled);
        ColumnDefinitions.Add(rest);
        var track = new Border { Background = Ui.Brush("Hover"), CornerRadius = new CornerRadius(height / 2) };
        SetColumnSpan(track, 2);
        Children.Add(track);
        var gradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), RelativeTransform = offset };
        gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.2));
        gradient.GradientStops.Add(new GradientStop(Color.FromArgb(130, 255, 255, 255), 0.5));
        gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.8));
        shine = new Rectangle { Fill = gradient, RadiusX = height / 2, RadiusY = height / 2, Visibility = Visibility.Collapsed };
        fill = new Border { CornerRadius = new CornerRadius(height / 2), Child = shine, MinWidth = height };
        Children.Add(fill);
        IsVisibleChanged += delegate { Animate(); };
        Set(null, BatteryPalette.Unknown, false);
    }

    internal void Set(int? percent, Color color, bool isCharging)
    {
        int value = percent ?? 0;
        filled.Width = new GridLength(value, GridUnitType.Star);
        rest.Width = new GridLength(100 - value, GridUnitType.Star);
        fill.Visibility = percent.HasValue ? Visibility.Visible : Visibility.Collapsed;
        fill.Background = Ui.Solid(color);
        charging = isCharging;
        Animate();
    }

    private void Animate()
    {
        bool run = charging && IsVisible;
        if (run == running) return;
        running = run;
        shine.Visibility = run ? Visibility.Visible : Visibility.Collapsed;
        offset.BeginAnimation(TranslateTransform.XProperty, run && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(-1, 1, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }
}
