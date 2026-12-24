using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

internal sealed class MainWindow : Window
{
    private static readonly int[] Hours = { 6, 24, 168, 336 };
    private static readonly string[] HourNames = { "6 часов", "Сутки", "7 дней", "14 дней" };
    private readonly DeviceHub hub;
    private readonly AppCommands commands;
    private readonly RadioButton[] navigation = new RadioButton[4];
    private readonly ScrollViewer body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly TextBlock footer = Ui.Paragraph("", "Muted", 12);
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
    private AppState state = new AppState();
    private HistoryReport history;
    private Discovery found;
    private bool loading, searching;
    private int period = 1;
    private Action update = delegate { }, historyChanged = delegate { };

    internal MainWindow(DeviceHub deviceHub, AppCommands appCommands)
    {
        hub = deviceHub;
        commands = appCommands;
        Ui.Prepare(this);
        Title = "ChargeGlance";
        Icon = Ui.Logo();
        Width = 1020;
        Height = 720;
        MinWidth = 780;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RestorePosition();
        Closing += delegate
        {
            Rect r = RestoreBounds;
            if (!r.IsEmpty) AppSettings.Window = string.Join(";", new[] { r.Left, r.Top, r.Width, r.Height, WindowState == WindowState.Maximized ? 1 : 0 }
                .Select(v => ((int)v).ToString(CultureInfo.InvariantCulture)));
        };

        string[] names = { "Устройства", "Настройки", "Диагностика", "О создателе" };
        string[] glyphs = { Glyphs.Devices, Glyphs.Settings, Glyphs.Diagnostics, Glyphs.Person };
        Action[] open = { ShowDevices, ShowSettings, ShowDiagnostics, ShowAbout };
        var menu = new StackPanel();
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            navigation[i] = new RadioButton { Style = Ui.Style("Nav"), GroupName = "nav",
                Content = Ui.Line(Ui.Icon(glyphs[i], 18), Ui.Margin(new TextBlock { Text = names[i] }, 12, 0, 0, 0)) };
            navigation[i].Click += delegate { open[index](); };
            menu.Children.Add(navigation[i]);
        }
        footer.VerticalAlignment = VerticalAlignment.Bottom;
        var side = new Grid { Margin = new Thickness(12, 20, 12, 16) };
        side.Children.Add(menu);
        side.Children.Add(Ui.Margin(footer, 12, 0, 4, 0));
        Content = Ui.Columns(new GridLength(200), Ui.Star)
            .Put(new Border { Background = Ui.Brush("Side"), Child = side }, 0).Put(body, 1);

        timer.Tick += delegate { if (WindowState != WindowState.Minimized) LoadHistory(); };
        Loaded += delegate { timer.Start(); LoadHistory(); Search(); };
        Closed += delegate { timer.Stop(); };
        ShowDevices();
    }

    private void RestorePosition()
    {
        var v = new List<int>();
        foreach (string part in AppSettings.Window.Split((char)59)) { int n; if (int.TryParse(part, out n)) v.Add(n); }
        if (v.Count != 5 || v[2] < MinWidth || v[3] < MinHeight) return;
        // The monitor may be gone: the title bar has to stay reachable.
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.Contains(new Rect(v[0] + 40, v[1] + 8, 120, 20))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = v[0]; Top = v[1]; Width = v[2]; Height = v[3];
        if (v[4] == 1) WindowState = WindowState.Maximized;
    }

    internal void Update(AppState next)
    {
        state = next;
        update();
    }

    // Lines of text and switches become hard to follow when a maximized window stretches them.
    private void Page(int navigationIndex, FrameworkElement content, Action onUpdate, Action onHistory = null, double maxWidth = 900)
    {
        for (int i = 0; i < navigation.Length; i++) navigation[i].IsChecked = i == navigationIndex;
        update = onUpdate;
        historyChanged = onHistory ?? delegate { };
        content.MaxWidth = maxWidth;
        body.Content = new Border { Padding = new Thickness(28, 22, 28, 28), Child = content, VerticalAlignment = VerticalAlignment.Top };
        body.ScrollToTop();
        update();
        historyChanged();
    }

    private static Grid Header(string title, UIElement action = null)
    {
        var grid = Ui.Columns(Ui.Star, GridLength.Auto).Put(Ui.Text(title, 24, "Text", true), 0);
        if (action != null) grid.Put(action, 1);
        return Ui.Margin(grid, 0, 0, 0, 18);
    }

    private static UIElement Section(string title, params UIElement[] children)
    {
        StackPanel stack = Ui.Stack(Ui.Margin(Ui.Text(title, 15, "Text", true), 0, 0, 0, 10));
        foreach (UIElement child in children) stack.Children.Add(child);
        return Ui.Margin(Ui.Card(stack), 0, 0, 0, 14);
    }

    // Name and explanation on the left, control at the right edge.
    private static Grid Row(string title, string hint, ChipRow control)
    {
        StackPanel label = Ui.Stack(Ui.Text(title));
        label.VerticalAlignment = VerticalAlignment.Center;
        if (hint != null) label.Children.Add(Ui.Margin(Ui.Paragraph(hint, "Muted", 12), 0, 2, 0, 0));
        control.VerticalAlignment = VerticalAlignment.Center;
        return Ui.Columns(Ui.Star, GridLength.Auto).Put(label, 0).Put(Ui.Margin(control, 16, 0, -6, -6), 1);
    }

    // The text report as two aligned columns.
    private static void ShowReport(StackPanel target, string report)
    {
        target.Children.Clear();
        foreach (string line in report.Replace(" п.п./ч", "% в час").Replace(" п.п.", "%").Split((char)10))
        {
            string[] parts = line.Trim().Split(new[] { "    ·    " }, StringSplitOptions.None);
            if (parts.Length == 2 && parts[0].EndsWith(" Гц")) parts = new[] { "Расход на " + parts[0] + ": " + parts[1] };
            foreach (string part in parts.Where(p => p != ""))
            {
                int colon = part.IndexOf(": ");
                if (colon < 0) target.Children.Add(Ui.Paragraph(part, "Muted", 12.5));
                else target.Children.Add(Ui.Margin(Ui.Columns(Ui.Star, GridLength.Auto).Put(Ui.Text(part.Substring(0, colon), 13, "Muted"), 0)
                    .Put(Ui.Text(part.Substring(colon + 2), 13), 1), 0, 3, 0, 3));
            }
        }
    }

    // ---------- Devices ----------

    internal void ShowDevices()
    {
        var tiles = new TilePanel();
        var cards = new Dictionary<string, BatteryPanel>();
        var hint = Ui.Button("", Glyphs.Add, ShowAdd, "Quiet");
        hint.HorizontalAlignment = HorizontalAlignment.Left;
        string keys = null;
        var add = Ui.Button("Добавить устройство", Glyphs.Add, ShowAdd, "Primary");
        Page(0, Ui.Stack(Header("Устройства", add), tiles, Ui.Margin(hint, -14, 12, 0, 0)), delegate
        {
            string next = string.Join("|", state.Devices.Select(d => d.Key));
            if (next != keys)
            {
                keys = next;
                tiles.Children.Clear();
                cards.Clear();
                foreach (TrackedDevice device in state.Devices)
                {
                    string key = device.Key;
                    var rows = state.RowsOf(device).ToList();
                    var grid = new Grid();
                    for (int i = 0; i < rows.Count; i++)
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition());
                        cards[rows[i].Key] = new BatteryPanel();
                        grid.Put(Ui.Margin(cards[rows[i].Key], i == 0 ? 0 : 25, 0, i == rows.Count - 1 ? 0 : 25, 0), i);
                    }
                    var card = new Button { Style = Ui.Style("CardButton"), Content = grid, Tag = rows.Count };
                    System.Windows.Automation.AutomationProperties.SetName(card, device.Name);
                    card.Click += delegate { ShowDevice(key); };
                    tiles.Children.Add(card);
                }
                if (state.Devices.Count == 0)
                    tiles.Children.Add(Ui.Paragraph("Пока ничего не отслеживается. Нажмите «Добавить устройство», и программа найдёт всё, что сообщает свой заряд."));
            }
            foreach (BatteryRow row in state.Rows()) if (cards.ContainsKey(row.Key)) cards[row.Key].Update(row);
            int more = found == null ? 0 : found.Found.Count(r => state.Devices.All(d => d.Key != r.Key));
            hint.Visibility = more > 0 ? Visibility.Visible : Visibility.Collapsed;
            hint.Content = Ui.Text((state.Devices.Count == 0 ? "Найдены устройства с аккумулятором: " : "Найдены ещё устройства с аккумулятором: ") + more, 13, "Muted");
        }, null, 1300);
    }

    // ---------- Add ----------

    internal void ShowAdd()
    {
        var list = new StackPanel();
        var others = new StackPanel();
        Button again = Ui.Button("Искать снова", Glyphs.Refresh, delegate { found = null; Search(); });
        var back = Ui.Button(null, Glyphs.Back, ShowDevices, "Quiet");
        var title = Ui.Line(Ui.Margin(back, -14, 0, 0, 0), Ui.Margin(Ui.Text("Добавить устройство", 24, "Text", true), 2, 0, 0, 0));
        var header = Ui.Margin(Ui.Columns(Ui.Star, GridLength.Auto).Put(title, 0).Put(again, 1), 0, 0, 0, 18);
        Discovery shown = null;
        bool first = true, wasSearching = false;
        var survey = Ui.Stack(
            Ui.Margin(Ui.Button("Сохранить сведения об устройствах", null, SaveSurvey), 0, 18, 0, 8),
            Ui.Paragraph("Файл описывает подключённые устройства и нужен, чтобы добавить поддержку нового. Журнала и истории заряда в нём нет.", "Muted", 12.5));
        Page(0, Ui.Stack(header, list, others, survey), delegate
        {
            again.IsEnabled = !searching;
            if (!first && shown == found && wasSearching == searching) return;
            first = false;
            shown = found;
            wasSearching = searching;
            list.Children.Clear();
            others.Children.Clear();
            if (found == null) { list.Children.Add(Ui.Paragraph("Поиск устройств…")); return; }
            foreach (DeviceReading reading in found.Found.OrderBy(r => r.Connected ? 0 : 1)) list.Children.Add(FoundRow(reading));
            if (found.Found.Count == 0) list.Children.Add(Ui.Paragraph("Устройств, сообщающих заряд, не найдено. Включите устройство, подключите его и повторите поиск."));
            if (found.Others.Count == 0) return;
            others.Children.Add(Ui.Margin(Ui.Text("Заряд прочитать нельзя", 15, "Text", true), 0, 18, 0, 6));
            others.Children.Add(Ui.Paragraph("Это проводные устройства или беспроводные с закрытым протоколом производителя: " + string.Join(", ", found.Others) + "."));
        });
        Search();
    }

    private UIElement FoundRow(DeviceReading r)
    {
        string details = r.Source + (r.Note != null ? " · " + r.Note : r.Connected ? ""
            : r.Percent.HasValue ? " · не подключено, показан последний известный заряд" : " · не отвечает: включите или подвигайте устройство");
        var name = Ui.Stack(Ui.Text(r.Name, 14.5, "Text", true), Ui.Paragraph(details, "Muted", 12.5));
        TextBlock percent = Ui.Text(r.Percent.HasValue ? (r.Approximate ? "≈" : "") + r.Percent + "%" : "", 18, "Text", true);
        percent.Foreground = Ui.Solid(r.Connected ? BatteryPalette.ForPercent(r.Percent) : BatteryPalette.Unknown);
        Button add = null;
        add = Ui.Button("Добавить", null, delegate
        {
            hub.Add(r);
            add.IsEnabled = false;
            add.Content = "Добавлено";
            commands.Changed();
            commands.Refresh();
        });
        if (hub.Contains(r.Key)) { add.IsEnabled = false; add.Content = "Добавлено"; }
        add.MinWidth = 104;
        return Ui.Margin(Ui.Card(Ui.Columns(new GridLength(40), Ui.Star, GridLength.Auto, GridLength.Auto)
            .Put(Ui.Icon(Glyphs.For(r.Kind), 24, "Muted"), 0).Put(Ui.Margin(name, 10, 0, 0, 0), 1)
            .Put(Ui.Margin(percent, 12, 0, 18, 0), 2).Put(add, 3)), 0, 0, 0, 8);
    }

    private async void Search()
    {
        if (searching || found != null) return;
        searching = true;
        update();
        try { found = await Task.Run(() => hub.Discover()); }
        catch (Exception ex) { ShowError(ex); }
        searching = false;
        update();
    }

    // ---------- One device ----------

    internal void ShowDevice(string key)
    {
        TrackedDevice device = state.Devices.FirstOrDefault(d => d.Key == key);
        if (device == null) { ShowDevices(); return; }
        bool am = device.IsAm;

        var name = new TextBox { Style = Ui.Style("Edit"), Text = device.Name, FontSize = 24, FontWeight = FontWeights.SemiBold, MaxLength = 60, ToolTip = "Изменить название" };
        Action rename = delegate
        {
            if (name.Text == device.Name) return;
            hub.Edit(key, d => d.Name = name.Text);
            commands.Changed();
            device = state.Devices.FirstOrDefault(d => d.Key == key) ?? device;
            name.Text = device.Name;
        };
        name.LostKeyboardFocus += delegate { rename(); };
        name.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { rename(); Keyboard.ClearFocus(); } };
        bool sure = false;
        Button remove = null;
        remove = Ui.Button("Не отслеживать", Glyphs.Delete, delegate
        {
            if (!sure) { sure = true; remove.Content = "Нажмите ещё раз, чтобы убрать"; return; }
            hub.Remove(key);
            commands.Changed();
            ShowDevices();
        }, "Quiet");
        var header = Ui.Margin(Ui.Columns(GridLength.Auto, Ui.Star, GridLength.Auto)
            .Put(Ui.Margin(Ui.Button(null, Glyphs.Back, ShowDevices, "Quiet"), -14, 0, 0, 0), 0).Put(Ui.Margin(name, -4, 0, 12, 0), 1).Put(remove, 2), 0, 0, 0, 16);

        var panels = new Dictionary<string, BatteryPanel>();
        var top = new Grid();
        foreach (BatteryRow row in state.RowsOf(device))
        {
            int column = top.ColumnDefinitions.Count;
            top.ColumnDefinitions.Add(new ColumnDefinition());
            top.Put(Ui.Margin(panels[row.Key] = new BatteryPanel(am), column == 0 ? 0 : 25, 0, am && column == 0 ? 25 : 0, 0), column);
        }
        var facts = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };

        var chart = new HistoryChart();
        var legend = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var range = new ChipRow(HourNames, period, delegate(int i) { period = i; historyChanged(); });

        var summary = Ui.Stack(top, facts);
        var content = Ui.Stack(header, Ui.Margin(Ui.Card(summary), 0, 0, 0, 14), Section("История заряда", range, chart, legend));
        ChipRow rate = null;
        StackPanel[] cells = null;
        TextBlock identity = null;
        Button exchange = null;
        if (am)
        {
            rate = new ChipRow(new[] { "1000 Гц", "8000 Гц" }, -1, i => commands.SetRate(i == 0 ? 1000 : 8000));
            summary.Children.Add(new Border { Height = 1, Background = Ui.Brush("Line"), Margin = new Thickness(0, 16, 0, 14) });
            summary.Children.Add(Row("Частота опроса", "На 8000 Гц мышь разряжается заметно быстрее.", rate));
        }
        content.Children.Add(Alerts(device));
        var wear = new StackPanel();
        content.Children.Add(Section("Состояние аккумулятора", wear));
        if (am)
        {
            identity = Ui.Text("", 13.5);
            exchange = Ui.Button("Поменять метки A и B", null, delegate { commands.SwitchCells(); });
            cells = new[] { new StackPanel(), new StackPanel() };
            var pair = Ui.Columns(Ui.Star, Ui.Star);
            for (int i = 0; i < 2; i++)
                pair.Put(Ui.Margin(Ui.Stack(Ui.Text("Аккумулятор " + (i == 0 ? "A" : "B"), 14, "Text", true), Ui.Margin(cells[i], 0, 8, 0, 0)), i == 0 ? 0 : 25, 14, i == 0 ? 25 : 0, 0), i);
            content.Children.Add(Section("Сравнение аккумуляторов за две недели",
                Ui.Columns(Ui.Star, GridLength.Auto).Put(identity, 0).Put(exchange, 1), pair,
                Ui.Margin(Ui.Paragraph("Метки A и B программа ведёт сама по совпадению заряда при замене. Если она пропустила замену, поправьте метки кнопкой: прошлая история не изменится.", "Muted", 12.5), 0, 12, 0, 0)));
        }
        else
        {
            var kinds = new ChipRow(Glyphs.KindNames, (int)device.Kind, delegate(int i)
            {
                hub.Edit(key, d => d.Kind = (DeviceKind)i);
                commands.Changed();
            });
            content.Children.Add(Section("Тип устройства", kinds));
        }

        Page(0, content, delegate
        {
            TrackedDevice d = state.Devices.FirstOrDefault(x => x.Key == key);
            if (d == null) return;
            foreach (BatteryRow row in state.RowsOf(d)) panels[row.Key].Update(row);
            facts.Children.Clear();
            foreach (var fact in am ? AmFacts(state.Am) : Facts(d))
                facts.Children.Add(Ui.Margin(Ui.Stack(Ui.Text(fact.Key, 12, "Muted"), Ui.Text(fact.Value, 15, "Text", true)), 0, 0, 34, 0));
            if (!am) return;
            BatteryStatus s = state.Am;
            rate.IsEnabled = s.LiveMouse && !state.RateBusy;
            if (!state.RateBusy) rate.Select(!s.FreshRate ? -1 : s.PollingHz == 1000 ? 0 : s.PollingHz == 8000 ? 1 : -1);
            identity.Text = s.CellPending ? "Замена распознаётся…" : s.MouseCell == null ? "" : "Сейчас в мыши " + s.MouseCell + ", в доке " + s.DockCell;
            exchange.IsEnabled = s.MouseCell != null && !s.CellPending;
        }, delegate
        {
            Wear(wear, key, am);
            if (history == null) return;
            List<ChartSeries> lines;
            if (am) lines = HistoryChart.ForAm(history);
            else
            {
                List<DevicePoint> points;
                history.Devices.TryGetValue(key, out points);
                lines = new List<ChartSeries> { new ChartSeries { Color = HistoryChart.Line, Points = points ?? new List<DevicePoint>() } };
            }
            chart.Set(lines, am ? history.Marks : new List<KeyValuePair<DateTime, string>>(), DateTime.UtcNow, Hours[period]);
            legend.Children.Clear();
            foreach (ChartSeries line in lines.Where(l => l.Name != null).Reverse())
                legend.Children.Add(Ui.Margin(Ui.Line(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = Ui.Solid(line.Color) },
                    Ui.Margin(Ui.Text(line.Name, 12.5, "Muted"), 7, 0, 0, 0)), 0, 0, 18, 0));
            if (am) for (int i = 0; i < 2; i++) ShowReport(cells[i], history.CellReport(i == 0 ? "A" : "B"));
        });
    }

    private UIElement Alerts(TrackedDevice device)
    {
        string key = device.Key;
        bool am = device.IsAm;
        var items = new List<UIElement>();
        var threshold = new ChipRow(AppSettings.Thresholds.Select(t => t + "%").ToArray(),
            Array.IndexOf(AppSettings.Thresholds, am ? AppSettings.SwapThreshold : device.Threshold), delegate(int i)
        {
            int value = AppSettings.Thresholds[i];
            if (am) commands.SetThreshold(value);
            else { hub.Edit(key, d => d.Threshold = value); commands.Changed(); }
        });
        items.Add(Ui.Margin(Row("Порог низкого заряда", null, threshold), 0, 0, 0, 4));
        if (am)
            for (int i = 0; i < AppSettings.AlertKeys.Length; i++)
            {
                string alert = AppSettings.AlertKeys[i];
                items.Add(Ui.Switch(AppSettings.AlertNames[i], AppSettings.AlertHints[i], AppSettings.Enabled(alert), v => AppSettings.SetAlert(alert, v)));
            }
        else
        {
            items.Add(Ui.Switch("Заряд ниже порога", "Один раз на пороге и ещё раз на 10%.", device.AlertLow, v => hub.Edit(key, d => d.AlertLow = v)));
            items.Add(Ui.Switch("Заряжено до 100%", "Когда заряд дошёл до 100%, пока устройство на связи.", device.AlertFull, v => hub.Edit(key, d => d.AlertFull = v)));
        }
        return Section("Уведомления", items.ToArray());
    }

    private static string Duration(int? minutes) { return minutes.HasValue ? RuntimeEstimator.Format(minutes.Value) : "мало данных"; }

    private static IEnumerable<KeyValuePair<string, string>> AmFacts(BatteryStatus s)
    {
        var list = new List<KeyValuePair<string, string>>();
        Action<string, string> add = (k, v) => list.Add(new KeyValuePair<string, string>(k, v));
        if (s.LiveMouse)
        {
            add("До порога " + AppSettings.SwapThreshold + "%", s.ForecastThreshold != AppSettings.SwapThreshold ? "уточняется"
                : s.ThresholdMinutes == 0 ? "порог достигнут" : Duration(s.ThresholdMinutes));
            add("Точность прогноза", s.MouseConfidence ?? "нет данных");
        }
        return list;
    }

    private static IEnumerable<KeyValuePair<string, string>> Facts(TrackedDevice d)
    {
        var list = new List<KeyValuePair<string, string>>();
        Action<string, string> add = (k, v) => list.Add(new KeyValuePair<string, string>(k, v));
        add("Средний расход", d.Drain.PerHour.HasValue ? d.Drain.PerHour.Value.ToString("0.#") + "% в час" : "мало данных");
        if (d.Health.HasValue) add("Ёмкость от новой", d.Health + "%");
        if (d.Cycles.HasValue) add("Циклы по данным батареи", d.Cycles.ToString());
        add("Источник", d.Source);
        return list;
    }

    private static void Wear(StackPanel target, string key, bool am)
    {
        target.Children.Clear();
        string[] keys = am ? new[] { "am-A@1000", "am-B@1000", "am-A@8000", "am-B@8000" } : new[] { key };
        string[] names = am ? new[] { "A · 1000 Гц", "B · 1000 Гц", "A · 8000 Гц", "B · 8000 Гц" } : new[] { "" };
        var rows = new List<string[]>();
        for (int i = 0; i < keys.Length; i++)
            foreach (UsageStats.Month month in UsageStats.For(keys[i]).Where(m => m.Drop > 0))
                rows.Add(new[] { month.Name, names[i], month.PerHour.HasValue ? month.PerHour.Value.ToString("0.##") + "% в час" : "мало данных", (month.Drop / 100).ToString("0.00") });
        if (rows.Count == 0)
        {
            target.Children.Add(Ui.Paragraph("Здесь появится расход по месяцам. Если он растёт при привычном использовании, аккумулятор изнашивается."));
            return;
        }
        var grid = Ui.Columns(new GridLength(130), new GridLength(am ? 130 : 0), new GridLength(150), Ui.Star);
        Action<string[], string> line = delegate(string[] values, string brush)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
            for (int i = 0; i < values.Length; i++) grid.Put(Ui.Text(values[i], 13, brush), i, row);
        };
        line(new[] { "Месяц", am ? "Аккумулятор" : "", "Расход", "Полных циклов" }, "Muted");
        foreach (string[] row in rows.OrderByDescending(r => r[0]).Take(16))
        {
            DateTime month = DateTime.ParseExact(row[0], "yyyyMM", CultureInfo.InvariantCulture);
            row[0] = month.ToString("MMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));
            line(row, "Text");
        }
        target.Children.Add(grid);
        target.Children.Add(Ui.Margin(Ui.Paragraph("Сравнивайте месяцы с похожей нагрузкой: рост расхода говорит об износе, только если вы пользуетесь устройством как раньше.", "Muted", 12.5), 0, 8, 0, 0));
    }

    // ---------- Settings ----------

    internal void ShowSettings()
    {
        var start = Ui.Switch("Запускать вместе с Windows", null, commands.AutoStart(), v => commands.SetAutoStart(v));
        var keys = new[] { AppSettings.LowestDevice }.Concat(state.Devices.Select(d => d.Key)).ToArray();
        var labels = new[] { "Самый разряженный" }.Concat(state.Devices.Select(d => d.Name)).ToArray();
        var tray = new ChipRow(labels, Array.IndexOf(keys, AppSettings.TrayDevice), delegate(int i)
        {
            AppSettings.TrayDevice = keys[i];
            commands.Changed();
        });
        var log = new ChipRow(new[] { "Выключен", "События", "Полный" }, (int)AppSettings.Logging, delegate(int i)
        {
            AppSettings.Logging = (LogMode)i;
        });
        Page(1, Ui.Stack(Header("Настройки"),
            Section("Программа", start, Ui.Margin(Ui.Text("Чей заряд показывать на значке в трее"), 0, 10, 0, 8), tray),
            Section("История", Row("Журнал", "Полный нужен для графиков. Хранится на этом компьютере до двух недель, не больше 50 МБ.", log))),
            delegate { if (AppSettings.Logging != LogMode.Debug) log.Select((int)AppSettings.Logging); });
    }

    // ---------- Diagnostics ----------

    internal void ShowDiagnostics()
    {
        var am = Ui.Paragraph("", "Text");
        var totals = Ui.Paragraph("", "Text");
        var events = Ui.Paragraph("", "Muted", 12.5);
        Button debug = null;
        debug = Ui.Button("Подробный журнал на 15 минут", null, delegate { AppSettings.Logging = LogMode.Debug; update(); });
        var buttons = new WrapPanel();
        foreach (Button b in new[] { Ui.Button("Открыть папку журналов", null, OpenLogs), Ui.Button("Сохранить отчёт", null, Export),
            Ui.Button("Сохранить сведения об устройствах", null, SaveSurvey), debug })
            buttons.Children.Add(Ui.Margin(b, 0, 0, 8, 8));
        Page(2, Ui.Stack(Header("Диагностика"), buttons, Ui.Margin((FrameworkElement)Section("Связь", am), 0, 8, 0, 14), Section("Журнал", totals), Section("Последние события", events)), delegate
        {
            debug.IsEnabled = AppSettings.Logging != LogMode.Debug;
            BatteryStatus s = state.Am;
            string text = state.AmDevice == null ? "" : string.Format("AM Infinity: {0}, опрос за {1} мс, мышь: {2}, док: {3}, частота: {4}{5}\n",
                s.Error ?? (s.DeviceFound ? "отвечает" : "ожидание"), s.DurationMs, s.MouseSource, s.DockSource, s.RateSource,
                s.Failure != null || s.RateFailure != null ? ", сбой: " + (s.Failure ?? s.RateFailure) : "");
            foreach (TrackedDevice d in state.Devices.Where(x => !x.IsAm))
                text += d.Name + ": " + d.Source + ", " + (d.Connected ? "на связи" : "не подключено") + "\n";
            am.Text = text == "" ? "Нет отслеживаемых устройств" : text.Trim();
            if (Journal.WriteError) footer.Text = "Журнал не записывается на диск";
        }, delegate
        {
            totals.Text = history == null ? "Чтение журнала…" : history.Diagnostics().Trim();
            events.Text = history == null ? "" : history.Recent.Count == 0 ? "Событий пока нет" : string.Join("\n", history.Recent.Reverse().Take(25));
        });
    }

    // ---------- About ----------

    internal void ShowAbout()
    {
        var logo = new Image { Source = Ui.Logo(), Width = 72, Height = 72 };
        StackPanel author = Ui.Stack(Ui.Text("Dekim", 26, "Text", true), Ui.Margin(Ui.Text("Идейный вдохновитель", 14.5, "Accent"), 0, 2, 0, 0));
        author.VerticalAlignment = VerticalAlignment.Center;
        Version version = typeof(MainWindow).Assembly.GetName().Version;
        Page(3, Ui.Stack(Header("О создателе"),
            Ui.Margin(Ui.Card(Ui.Stack(Ui.Line(logo, Ui.Margin(author, 20, 0, 0, 0)),
                Ui.Margin(Ui.Paragraph("Хотел видеть заряд мыши AM Infinity прямо в Windows, без отдельной программы. Из этой идеи выросло приложение для всех беспроводных устройств."), 0, 16, 0, 0))), 0, 0, 0, 14),
            Section("Модели-разработчики",
                Credit("Grok 4.7", "Первопроходец: реализовал базовую функцию, считывание информации о заряде"),
                Credit("GPT-6.3 Astra", "Версии 1.x: поддержка AM Infinity, прогноз и аналитика"),
                Credit("Claude Opus 5.6", "Версии 2.x: любые устройства, новый интерфейс, установщик")),
            Section("Программа", Ui.Paragraph("ChargeGlance, версия " + version.ToString(2) + ". Все данные хранятся только на этом компьютере."))), delegate { });
    }

    private static UIElement Credit(string name, string part)
    {
        StackPanel text = Ui.Stack(Ui.Text(name, 14.5, "Text", true), Ui.Margin(Ui.Text(part, 12.5, "Muted"), 0, 1, 0, 0));
        return Ui.Margin(Ui.Columns(new GridLength(36), Ui.Star).Put(new VectorIcon(Glyphs.Spark, 22) { Brush = Ui.Brush("Muted"), HorizontalAlignment = HorizontalAlignment.Left }, 0).Put(text, 1), 0, 6, 0, 6);
    }

    private void OpenLogs()
    {
        try { Directory.CreateDirectory(Journal.Folder); Process.Start("explorer.exe", "\"" + Journal.Folder + "\""); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void SaveSurvey()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "chargeglance-devices-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt",
            Filter = "Текст (*.txt)|*.txt", Title = "Сведения об устройствах: имена и описания, без журнала и истории" };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        try
        {
            string text = await Task.Run(() => DeviceSurvey.Text());
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
            footer.Text = "Сведения сохранены";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "battery-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip",
            Filter = "ZIP (*.zip)|*.zip", Title = "Отчёт и журнал событий, включая время активности" };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        try
        {
            await Task.Run(() => HistoryReport.Load().Export(path));
            footer.Text = "Отчёт сохранён";
        }
        catch (Exception ex) { ShowError(ex); }
    }

    internal void Display(HistoryReport report)
    {
        history = report;
        historyChanged();
    }

    private async void LoadHistory()
    {
        if (loading) return;
        loading = true;
        try
        {
            if (history == null) history = await Task.Run(() => HistoryReport.Load());
            else history.Append(await Task.Run(() => history.ReadNew()));
            historyChanged();
        }
        catch (Exception ex) { ShowError(ex); }
        loading = false;
    }

    private void ShowError(Exception ex)
    {
        Journal.Failure("window", ex);
        footer.Text = "Ошибка: " + ex.Message;
    }
}

// Icon, name, large percentage, bar and status of one battery.
internal sealed class BatteryPanel : StackPanel
{
    private readonly VectorIcon icon = new VectorIcon("", 22);
    private readonly TextBlock name = Ui.Text("", 14, "Text", true), percent = Ui.Text("", 34, "Text", true), status = Ui.Text("", 13, "Muted");
    private readonly ChargeBar bar = new ChargeBar(7);

    internal BatteryPanel(bool titled = true)
    {
        if (titled) Children.Add(Ui.Columns(GridLength.Auto, Ui.Star).Put(icon, 0).Put(Ui.Margin(name, 10, 0, 0, 0), 1));
        Children.Add(Ui.Margin(percent, 0, titled ? 8 : 0, 0, 8));
        Children.Add(bar);
        Children.Add(Ui.Margin(status, 0, 10, 0, 0));
    }

    internal void Update(BatteryRow row)
    {
        Brush color = Ui.Solid(row.Color);
        icon.Data = row.Glyph;
        icon.Brush = Ui.Brush(row.Connected ? "Text" : "Muted");
        name.Text = row.Name;
        name.Foreground = Ui.Brush(row.Connected ? "Text" : "Muted");
        percent.Text = row.PercentText;
        percent.Foreground = color;
        bar.Set(row.Percent, row.Color, row.Charging);
        Ui.ShowStatus(status, row);
    }
}

// Equal tiles that fill the width. Tag = 2 makes a tile twice as wide when there is room.
internal sealed class TilePanel : Panel
{
    private const double MinTile = 250, Gap = 14;

    private double Layout(double width, bool arrange)
    {
        int columns = Math.Max(1, (int)((width + Gap) / (MinTile + Gap)));
        double tile = (width - Gap * (columns - 1)) / columns, y = 0, height = 0;
        int column = 0;
        var line = new List<KeyValuePair<UIElement, Rect>>();
        Action flush = delegate
        {
            foreach (var item in line) if (arrange) item.Key.Arrange(new Rect(item.Value.X, y, item.Value.Width, height));
            line.Clear();
        };
        foreach (UIElement child in InternalChildren)
        {
            object tag = ((FrameworkElement)child).Tag;
            int span = child is TextBlock ? columns : Math.Min(columns, tag is int ? (int)tag : 1);
            if (column + span > columns) { flush(); y += height + Gap; height = 0; column = 0; }
            double childWidth = tile * span + Gap * (span - 1);
            if (!arrange) child.Measure(new Size(childWidth, double.PositiveInfinity));
            line.Add(new KeyValuePair<UIElement, Rect>(child, new Rect(column * (tile + Gap), 0, childWidth, 0)));
            height = Math.Max(height, child.DesiredSize.Height);
            column += span;
        }
        flush();
        return y + height;
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsInfinity(available.Width) ? 800 : available.Width;
        return new Size(width, Layout(width, false));
    }

    protected override Size ArrangeOverride(Size final)
    {
        Layout(final.Width, true);
        return final;
    }
}
