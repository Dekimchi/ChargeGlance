using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;

internal sealed partial class HistoryReport
{
    private sealed class Profile
    {
        internal int Segments, Full, Rejected;
        internal long Points, Seconds;
        internal readonly List<double> Errors = new List<double>();
    }

    private readonly SortedDictionary<string, Profile> profiles = new SortedDictionary<string, Profile>();
    private readonly Dictionary<string, long> offsets = new Dictionary<string, long>();
    private int samples, swaps, timeouts, invalid, corrections, reinserted, maxDelay;
    private long polls, failed, retries, ms, dropped;
    private DateTime first = DateTime.MaxValue, last = DateTime.MinValue;

    internal static HistoryReport Load(string path = null)
    {
        var report = new HistoryReport();
        report.Read(path, report.TryAdd);
        return report;
    }

    // Reads only what was appended since the previous call. Parsing is slow and safe off the UI thread;
    // the returned rows are then applied by Append on the thread that owns the report.
    internal List<Dictionary<string, object>> ReadNew()
    {
        var rows = new List<Dictionary<string, object>>();
        Read(null, rows.Add);
        return rows;
    }

    internal void Append(List<Dictionary<string, object>> rows)
    {
        foreach (var row in rows) TryAdd(row);
        Prune();
    }

    private void TryAdd(Dictionary<string, object> row)
    {
        try { Add(row); }
        catch (Exception) { invalid++; }
    }

    private void Read(string path, Action<Dictionary<string, object>> accept)
    {
        var json = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 8 };
        foreach (string file in Files(path))
        {
            long offset;
            offsets.TryGetValue(file, out offset);
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (input.Length <= offset) continue;
                var bytes = new byte[input.Length - offset];
                input.Position = offset;
                int length = 0, n;
                while (length < bytes.Length && (n = input.Read(bytes, length, bytes.Length - length)) > 0) length += n;
                if (length == 0) continue;
                // An unfinished last line stays for the next call.
                int end = Array.LastIndexOf(bytes, (byte)10, length - 1) + 1;
                if (end < length && offset == 0) invalid++;
                offsets[file] = offset + end;
                Bytes += end;
                var lines = new StringReader(System.Text.Encoding.UTF8.GetString(bytes, 0, end));
                string line;
                while ((line = lines.ReadLine()) != null)
                {
                    Dictionary<string, object> row = null;
                    try { row = json.Deserialize<Dictionary<string, object>>(line.TrimStart((char)0xFEFF)); }
                    catch (Exception) { }
                    accept(row);
                }
            }
        }
    }

    internal static string[] Files(string path = null)
    {
        if (path != null) return new[] { path };
        if (!Directory.Exists(Journal.Folder)) return new string[0];
        var files = Directory.GetFiles(Journal.Folder, "events-*.jsonl");
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        return files;
    }

    internal static int Print(TextWriter output, bool replay = false, string path = null)
    {
        try
        {
            var report = Load(path);
            report.PrintSummary(output);
            if (replay) output.WriteLine(report.Replay());
        }
        catch (Exception ex)
        {
            output.WriteLine("Ошибка чтения истории: " + ex.GetType().Name);
            return 1;
        }
        return 0;
    }

    private void Add(Dictionary<string, object> row)
    {
        if (row == null || Convert.ToInt32(row["schema"]) != 1) { invalid++; return; }
        DateTime at = DateTime.Parse((string)row["ts_utc"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        if (at < first) first = at;
        if (at > last) last = at;
        if (row.ContainsKey("dropped")) dropped += Convert.ToInt32(row["dropped"]);
        string name = (string)row["event"];
        Capture(row, at, name);
        switch (name)
        {
            case "battery_sample": samples++; break;
            case "swap_candidate": swaps++; break;
            case "correction_timeout": timeouts++; break;
            case "correction_end":
                if ((string)row["reason"] == "reinserted") reinserted++;
                else
                {
                    maxDelay = Math.Max(maxDelay, Convert.ToInt32(row["seconds"]));
                    corrections++;
                }
                break;
            case "poll_summary":
                polls += Convert.ToInt32(row["polls"]);
                failed += Convert.ToInt32(row["failed"]);
                retries += Convert.ToInt32(row["retries"]);
                ms += Convert.ToInt64(row["total_ms"]);
                break;
            case "cycle_end":
            case "interval":
                string key = (string)row["profile"];
                Profile p;
                if (!profiles.TryGetValue(key, out p)) profiles[key] = p = new Profile();
                if (name == "cycle_end")
                {
                    p.Segments++;
                    if ((string)row["reason"] == "full") p.Full++;
                    break;
                }
                if (!(bool)row["accepted"]) { p.Rejected++; break; }
                int points = Convert.ToInt32(row["points"]), seconds = Convert.ToInt32(row["seconds"]);
                int predicted = Convert.ToInt32(row["predicted_seconds"]);
                if (points <= 0 || seconds <= 0 || predicted < 0) { invalid++; break; }
                p.Errors.Add(Math.Abs((double)seconds - predicted) / 60);
                p.Points += points;
                p.Seconds += seconds;
                break;
        }
    }

    internal void PrintSummary(TextWriter output)
    {
        if (last == DateTime.MinValue)
        {
            output.WriteLine("Истории пока нет. Включите «Журнал → Аналитика». Пропущено строк: " + invalid);
            return;
        }
        output.WriteLine("История: {0:g} — {1:g}. Снимков: {2}. Пропущено строк: {3}, потеряно событий: {4}.",
            first.ToLocalTime(), last.ToLocalTime(), samples, invalid, dropped);
        if (polls != 0)
            output.WriteLine("Опросы (закрытые сводки): {0}, с ошибками: {1}, повторов HID: {2}, среднее: {3:F0} мс.",
                polls, failed, retries, (double)ms / polls);
        output.WriteLine("Предполагаемых замен: {0}, возвратов: {1}, тайм-аутов коррекции: {2}.", swaps, reinserted, timeouts);
        if (corrections > 0)
            output.WriteLine("Изменение показаний дока после подстановки: {0} случаев, максимум {1} с.", corrections, maxDelay);
        bool measured = false;
        foreach (var pair in profiles)
        {
            Profile p = pair.Value;
            string label = pair.Key == "dock" ? "Док" : "Мышь " + pair.Key + " Гц";
            output.WriteLine("{0}: завершено участков {1}, принято интервалов {2}, отклонено {3}.",
                label, p.Segments, p.Errors.Count, p.Rejected);
            if (pair.Key == "dock") output.WriteLine("  Участков до 100%: " + p.Full);
            if (p.Errors.Count == 0) continue;
            measured = true;
            p.Errors.Sort();
            int n = p.Errors.Count;
            double median = (p.Errors[(n - 1) / 2] + p.Errors[n / 2]) / 2;
            output.WriteLine("  {0} п.п. за {1:F1} мин, скорость {2:F2} п.п./ч.",
                p.Points, p.Seconds / 60.0, p.Points * 3600.0 / p.Seconds);
            output.WriteLine("  Абсолютная ошибка времени интервала: медиана {0:F1} мин, P90 {1:F1} мин.",
                median, p.Errors[(int)Math.Ceiling(n * 0.9) - 1]);
        }
        if (!measured) output.WriteLine("Для калибровки пока недостаточно непрерывных измерений.");
    }
}
