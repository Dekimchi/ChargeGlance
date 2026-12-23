using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

internal sealed class HistoryPoint
{
    internal DateTime At;
    internal int? Mouse, Dock, RawDock, Hz;
    internal string Cell;
    internal bool Estimated, Break, MouseBreak, DockBreak;
}

internal sealed class DevicePoint
{
    internal DateTime At;
    internal int Percent;
    internal bool Break;
}

internal sealed partial class HistoryReport
{
    internal readonly Dictionary<string,List<DevicePoint>> Devices = new Dictionary<string,List<DevicePoint>>();
    private readonly HashSet<string> offline = new HashSet<string>();
    private DateTime brokenAt = DateTime.MinValue;
    internal long Bytes;
    internal int MaxMs;
    internal readonly List<HistoryPoint> Points = new List<HistoryPoint>();
    internal readonly List<KeyValuePair<DateTime,string>> Marks = new List<KeyValuePair<DateTime,string>>();
    internal readonly Queue<string> Recent = new Queue<string>();
    private string session;
    private bool split, splitMouse, splitDock;

    private static string Value(Dictionary<string,object> row, string key)
    {
        object value;
        return row.TryGetValue(key, out value) ? Convert.ToString(value) : "";
    }

    private static int? Number(Dictionary<string,object> row, string key, int max)
    {
        int n;
        return int.TryParse(Value(row, key), out n) && n >= 0 && n <= max ? (int?)n : null;
    }

    private void Capture(Dictionary<string,object> row, DateTime at, string name)
    {
        string label = null;
        switch (name)
        {
            case "app_start": case "resume": case "suspend": case "app_stop":
                split = true;
                brokenAt = at;
                break;
            case "device_sample":
                CaptureDevice(row, at);
                return;
            case "cycle_end":
                if (Value(row,"profile") == "dock") splitDock = Value(row,"reason") != "full";
                else splitMouse = true;
                break;
            case "link_changed":
                label = Value(row,"online") == "True" ? "На связи" : "Нет связи";
                splitMouse = true;
                break;
            case "rate_changed":
                label = Value(row,"fresh") == "True" ? Value(row,"hz") + " Гц" : "Частота неизвестна";
                break;
            case "swap_candidate": label = "Возможная замена"; break;
            case "cell_swap": label = "Замена · в мыши " + Value(row,"mouse_cell"); split = true; break;
            case "cell_manual": label = "Метки исправлены"; split = true; break;
            case "dock_full": label = "Док 100%"; break;
            case "poll_summary":
                MaxMs = Math.Max(MaxMs, Number(row, "max_ms", int.MaxValue) ?? 0);
                return;
            case "battery_sample":
                string source = Value(row,"dock_source");
                string current = Value(row,"session");
                int? age = Number(row, "rate_age_s", 60);
                string cell = Value(row, "mouse_cell");
                Points.Add(new HistoryPoint {
                    At = at, Mouse = Value(row,"mouse_source") == "hid" ? Number(row,"mouse_raw_pct",100) : null,
                    Dock = source == "hid" || source == "estimated" ? Number(row,"dock_display_pct",100) : null,
                    Estimated = source == "estimated", RawDock = Number(row,"dock_raw_pct",100),
                    Hz = age.HasValue ? Number(row,"polling_hz",8000) : null,
                    Cell = cell == "A" || cell == "B" ? cell : null,
                    Break = split || current != session || Points.Count == 0 || at < Points.Last().At
                        || (at - Points.Last().At).TotalSeconds > 90,
                    MouseBreak = splitMouse, DockBreak = splitDock
                });
                session = current;
                split = splitMouse = splitDock = false;
                return;
            case "hid_attempt": if (Value(row, "result") == "accepted") return; break;
        }
        // Link and rate changes stay in the event list; on the chart they would hide the useful marks.
        if (label != null && (name.StartsWith("cell_") || name == "swap_candidate" || name == "dock_full")) Marks.Add(new KeyValuePair<DateTime,string>(at, label));
        string details = string.Join("  ", new[] { "source","stage","code","type","reason","operation","result","target_hz" }
            .Select(k => Value(row,k)).Where(x => x != ""));
        Recent.Enqueue(at.ToLocalTime().ToString("dd.MM HH:mm:ss") + "    " + (label ?? name) + "  " + details);
        if (Recent.Count > 40) Recent.Dequeue();
    }

    private void CaptureDevice(Dictionary<string,object> row, DateTime at)
    {
        string key = Value(row, "key");
        int? percent = Number(row, "pct", 100);
        if (Value(row, "connected") != "True" || !percent.HasValue) { offline.Add(key); return; }
        List<DevicePoint> list;
        if (!Devices.TryGetValue(key, out list)) Devices[key] = list = new List<DevicePoint>();
        DateTime before = list.Count == 0 ? DateTime.MinValue : list[list.Count - 1].At;
        list.Add(new DevicePoint { At = at, Percent = percent.Value,
            Break = offline.Remove(key) || at < before || (brokenAt >= before && brokenAt <= at) || (at - before).TotalMinutes > 12 });
    }

    // The journal keeps two weeks, so an open window must not grow without limit.
    private void Prune()
    {
        DateTime edge = last.AddDays(-14);
        Points.RemoveAll(p => p.At < edge);
        Marks.RemoveAll(m => m.Key < edge);
        foreach (var list in Devices.Values) list.RemoveAll(p => p.At < edge);
    }

    internal string Diagnostics()
    {
        return string.Format("Журналы: {0:F2} МиБ   ·   Снимки: {1}   ·   Ошибки строк: {2}   ·   Потери очереди: {3}\r\n",
            Bytes / 1048576.0, samples, invalid, dropped)
            + (polls == 0 ? "Нет завершённых сводок опросов" :
                string.Format("Опросы: {0}   ·   Ошибки: {1}   ·   Повторы: {2}   ·   В среднем: {3:F0} мс   ·   Макс.: {4} мс",
                    polls, failed, retries, (double)ms / polls, MaxMs));
    }

    internal string Replay()
    {
        var result = new SortedDictionary<string,List<double[]>>();
        Action<string,double,double,double> record = (key,actual,linear,curve) =>
        {
            if (!result.ContainsKey(key)) result[key] = new List<double[]>();
            result[key].Add(new[] {Math.Abs(linear - actual) / 60, Math.Abs(curve - actual) / 60});
        };
        var mouse = new RuntimeEstimator(false, record);
        var dock = new RuntimeEstimator(true, record);
        foreach (HistoryPoint p in Points)
        {
            if (p.Break || p.MouseBreak) mouse.End("gap");
            if (p.Break || p.DockBreak) dock.End("gap");
            var s = new BatteryStatus { UpdatedAt = p.At, DeviceFound = true, MouseOnline = p.Mouse.HasValue,
                MousePercent = p.Mouse, DockPercent = p.RawDock, DockEstimated = p.Estimated,
                DockUnconfirmed = !p.Dock.HasValue, PollingHz = p.Hz, RateAt = p.At };
            mouse.Observe(s);
            dock.Observe(s);
        }
        var text = new StringBuilder("Повтор снимков: " + Points.Count + ". Средняя абсолютная ошибка времени интервала:\r\n");
        foreach (var pair in result)
            text.AppendFormat("{0} · {1} интервалов   |   линейная: {2:F1} мин   |   по диапазонам: {3:F1} мин\r\n",
                pair.Key == "dock" ? "Док" : pair.Key + " Гц", pair.Value.Count,
                pair.Value.Average(x => x[0]), pair.Value.Average(x => x[1]));
        if (result.Count == 0) text.Append("Недостаточно данных: нужно ≥ 2 п.п. и 20 мин для мыши или 8 мин для дока.\r\n");
        return text.ToString();
    }

    // Samples without an assigned identity (including 1.1) must not be credited to either cell.
    internal string CellReport(string cell)
    {
        double online = 0, charging = 0, drop = 0, rise = 0;
        double runSeconds = 0, chargeSeconds = 0, finishedChargeSeconds = 0;
        int runs = 0;
        int full = 0;
        var ranges = new Dictionary<int,double[]>();
        DateTime middle = first == DateTime.MaxValue ? first : first.AddTicks((last - first).Ticks / 2);
        for (int i = 1; i < Points.Count; i++)
        {
            HistoryPoint a = Points[i-1], b = Points[i];
            if (b.Break || a.Cell != b.Cell || b.Cell == null)
            {
                runSeconds = chargeSeconds = 0;
                continue;
            }
            double seconds = (b.At - a.At).TotalSeconds;
            if (seconds <= 0) continue;
            if (b.Cell == cell)
            {
                int? delta = a.Mouse - b.Mouse;
                if (b.MouseBreak || !delta.HasValue || delta < 0 || delta > 5 || !a.Hz.HasValue || a.Hz != b.Hz)
                {
                    runSeconds = 0;
                    continue;
                }
                if (runSeconds == 0) runs++;
                runSeconds += seconds;
                drop += delta.Value;
                online += seconds;
                if (!ranges.ContainsKey(a.Hz.Value)) ranges[a.Hz.Value] = new double[4];
                int index = b.At < middle ? 0 : 2;
                ranges[a.Hz.Value][index] += seconds;
                ranges[a.Hz.Value][index+1] += delta.Value;
            }
            else
            {
                int? delta = b.Dock - a.Dock;
                if (!delta.HasValue || a.Estimated || b.Estimated || delta < 0 || delta > 5 || a.Dock == 100 || b.DockBreak)
                {
                    chargeSeconds = 0;
                    continue;
                }
                chargeSeconds += seconds;
                if (b.Dock == 100)
                {
                    full++;
                    finishedChargeSeconds += chargeSeconds;
                    chargeSeconds = 0;
                }
                rise += delta.Value;
                charging += seconds;
            }
        }
        if (online + charging == 0) return "Пока нет пары последовательных измерений с этой меткой.";
        var text = new StringBuilder();
        text.AppendFormat("В мыши: {0:F1} ч    ·    Расход: {1:F0} п.п.\r\n", online / 3600, drop);
        text.AppendFormat("Эквивалент полных разрядов: {0:F2}\r\n", drop / 100);
        if (runs > 0) text.AppendFormat("Средний участок работы: {0:F1} мин\r\n", online / runs / 60);
        text.AppendFormat("В доке до 100%: {0:F1} ч    ·    Зарядок до 100%: {1}\r\n", charging/3600, full);
        if (full > 0) text.AppendFormat("Средний участок до 100%: {0:F1} мин\r\n", finishedChargeSeconds / full / 60);
        if (rise > 0) text.AppendFormat("Набор заряда: {0:F2} п.п./ч\r\n", rise*3600/charging);
        foreach (var pair in ranges.OrderBy(x=>x.Key))
        {
            var r = pair.Value;
            text.AppendFormat("\r\n{0} Гц    ·    {1:F2} п.п./ч\r\n", pair.Key, 3600*(r[1]+r[3])/(r[0]+r[2]));
            if (r[1] >= 10 && r[3] >= 10 && r[0] >= 1200 && r[2] >= 1200)
            {
                double trend = 100 * (r[2]*r[1]/(r[0]*r[3]) - 1);
                text.AppendFormat("Время на 1 п.п.: {0:+0;-0;0}% к первой половине\r\n", trend);
                if (trend <= -20) text.AppendLine("Проверьте расход при сопоставимой нагрузке.");
            }
            else text.AppendLine("Для сравнения периодов мало данных.");
        }
        return text.ToString();
    }

    internal void Export(string path)
    {
        var summary = new StringWriter();
        PrintSummary(summary);
        summary.WriteLine(Replay());
        foreach (var cell in new[]{"A","B"}) summary.WriteLine(cell + "\r\n" + CellReport(cell));
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("report.txt").Open(), Encoding.UTF8))
                    writer.Write(summary.ToString());
                using (var writer = new StreamWriter(zip.CreateEntry("events.jsonl").Open()))
                foreach (var file in Files())
                using (var reader = new StreamReader(new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete)))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null) writer.WriteLine(line);
                }
            }
            if (File.Exists(path)) File.Replace(temporary,path,null);
            else File.Move(temporary,path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
