using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Rate of change learned from the moments when the percentage changes.
// Edges matter: headsets report in steps of 10%, so a window started mid-step would be biased.
internal sealed class RateModel
{
    internal const int MinimumPoints = 5;
    private const double Memory = 200; // points kept with full weight
    internal double Points, Seconds;

    internal void Learn(int points, double seconds)
    {
        if (points <= 0 || seconds < points * 5) return; // faster than 5 s per point is a jump
        Points += points;
        Seconds += seconds;
        if (Points > Memory) { double k = Memory / Points; Points *= k; Seconds *= k; }
    }

    internal int? Minutes(int points)
    {
        if (Points < MinimumPoints || points <= 0) return null;
        return Math.Max(1, (int)Math.Round(points * Seconds / Points / 60));
    }

    internal double? PerHour { get { return Points < MinimumPoints ? (double?)null : Points * 3600 / Seconds; } }
}

internal sealed class TrackedDevice
{
    internal const string AmKey = "am";
    internal string Key, Name, Source;
    internal DeviceKind Kind;
    internal int Threshold = 20;
    internal bool AlertLow = true, AlertFull = true;
    internal DateTime Added, LastSeen;
    internal int? Percent, Health, Cycles;
    internal bool? Charging;
    internal bool Connected, Approximate;
    internal RateModel Drain = new RateModel(), Charge = new RateModel();

    // Runtime only.
    internal DateTime LastPoll, SampledAt, SavedAt, EdgeAt;
    internal int Direction, WarnedAt = 101;
    internal bool Dirty, SampledLink;
    internal int? SampledPercent;
    internal bool? SampledCharging;

    internal bool IsAm { get { return Key == AmKey; } }
    internal bool IsCharging { get { return Connected && Charging == true && Percent < 100; } }
    internal int? MinutesLeft { get { return Connected && !Approximate && Charging != true && Direction <= 0 && Percent.HasValue ? Drain.Minutes(Percent.Value) : null; } }
    internal int? MinutesToFull { get { return IsCharging ? Charge.Minutes(100 - Percent.Value) : null; } }

    internal TrackedDevice Copy()
    {
        var copy = (TrackedDevice)MemberwiseClone();
        copy.Drain = new RateModel { Points = Drain.Points, Seconds = Drain.Seconds };
        copy.Charge = new RateModel { Points = Charge.Points, Seconds = Charge.Seconds };
        return copy;
    }
}

internal sealed class Notice
{
    internal string Key, Type, Title, Text;
}

internal sealed class Discovery
{
    internal readonly List<DeviceReading> Found = new List<DeviceReading>();
    internal readonly List<string> Others = new List<string>();
}

// The list of devices chosen by the user. Methods are called from the poll thread and from the UI.
internal sealed class DeviceHub
{
    private readonly object gate = new object();
    private readonly List<TrackedDevice> devices = new List<TrackedDevice>();
    private readonly IBatterySource[] sources;
    private readonly Dictionary<IBatterySource, DateTime> due = new Dictionary<IBatterySource, DateTime>();

    internal DeviceHub(IBatterySource[] batterySources = null)
    {
        sources = batterySources ?? BatterySources.All();
        if (!Directory.Exists(StateStore.Root)) return;
        foreach (string file in Directory.GetFiles(StateStore.Root, "device-*.txt"))
        {
            TrackedDevice d = LoadDevice(Path.GetFileName(file));
            if (d != null) devices.Add(d);
        }
        devices.Sort((a, b) => a.IsAm != b.IsAm ? (a.IsAm ? -1 : 1) : a.Added.CompareTo(b.Added));
    }

    // Versions before 2.0 followed only AM Infinity.
    internal void Migrate()
    {
        if (AppSettings.DevicesReady) return;
        if (File.Exists(Path.Combine(StateStore.Root, "mouse-cache.txt")) || BatteryReader.Present()) AddAm();
        AppSettings.DevicesReady = true;
    }

    private static string FileName(string key) { return "device-" + key + ".txt"; }

    private static TrackedDevice LoadDevice(string file)
    {
        var data = StateStore.Load(file);
        string key, name, text;
        if (!data.TryGetValue("key", out key) || FileName(key) != file || !data.TryGetValue("name", out name)) return null;
        var d = new TrackedDevice { Key = key, Name = name, Added = StateStore.Timestamp(data, "addedUtc"),
            LastSeen = StateStore.Timestamp(data, "seenUtc"), Percent = StateStore.Number(data, "percent", 0, 100),
            Threshold = StateStore.Number(data, "threshold", 5, 50) ?? 20,
            AlertLow = StateStore.Number(data, "alertLow", 0, 1) != 0, AlertFull = StateStore.Number(data, "alertFull", 0, 1) != 0,
            Approximate = StateStore.Number(data, "approx", 0, 1) == 1 };
        d.Source = data.TryGetValue("source", out text) ? text : "";
        DeviceKind kind;
        if (data.TryGetValue("kind", out text) && Enum.TryParse(text, out kind) && Enum.IsDefined(typeof(DeviceKind), kind)) d.Kind = kind;
        LoadRate(data, "drain", d.Drain);
        LoadRate(data, "charge", d.Charge);
        return d;
    }

    private static void LoadRate(Dictionary<string, string> data, string prefix, RateModel model)
    {
        string p, s;
        double points, seconds;
        if (data.TryGetValue(prefix + "Points", out p) && data.TryGetValue(prefix + "Seconds", out s)
            && double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out points)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
            && points > 0 && points <= 200 && seconds > 0 && seconds < 1e9)
        {
            model.Points = points;
            model.Seconds = seconds;
        }
    }

    private static void Save(TrackedDevice d, DateTime now)
    {
        d.SavedAt = now;
        d.Dirty = !StateStore.Save(FileName(d.Key), "key", d.Key, "name", d.Name, "source", d.Source, "kind", d.Kind,
            "addedUtc", d.Added.Ticks, "seenUtc", d.LastSeen.Ticks, "percent", d.Percent, "threshold", d.Threshold,
            "alertLow", d.AlertLow ? 1 : 0, "alertFull", d.AlertFull ? 1 : 0, "approx", d.Approximate ? 1 : 0,
            "drainPoints", d.Drain.Points, "drainSeconds", d.Drain.Seconds,
            "chargePoints", d.Charge.Points, "chargeSeconds", d.Charge.Seconds);
    }

    internal List<TrackedDevice> Snapshot() { lock (gate) return devices.Select(d => d.Copy()).ToList(); }
    internal bool AmTracked { get { lock (gate) return devices.Any(d => d.IsAm); } }
    internal bool Contains(string key) { lock (gate) return devices.Any(d => d.Key == key); }

    private void AddAm()
    {
        Add(new DeviceReading { Key = TrackedDevice.AmKey, Name = "AM Infinity 8K", Source = "Angry Miao", Kind = DeviceKind.Mouse });
    }

    internal void Add(DeviceReading r)
    {
        lock (gate)
        {
            if (devices.Any(x => x.Key == r.Key)) return;
            var d = new TrackedDevice { Key = r.Key, Name = r.Name, Source = r.Source, Kind = r.Kind, Added = DateTime.UtcNow };
            if (d.IsAm) devices.Insert(0, d); else devices.Add(d);
            if (!d.IsAm) Apply(d, r, DateTime.UtcNow, new List<Notice>());
            Save(d, DateTime.UtcNow);
        }
        Journal.Event("device_added", "key", r.Key, "source", r.Source);
    }

    internal void Remove(string key)
    {
        lock (gate)
        {
            devices.RemoveAll(d => d.Key == key);
            try { File.Delete(Path.Combine(StateStore.Root, FileName(key))); }
            catch (Exception ex) { Journal.Failure("device_remove", ex); }
        }
        Journal.Event("device_removed", "key", key);
    }

    internal void Edit(string key, Action<TrackedDevice> change)
    {
        lock (gate)
        {
            TrackedDevice d = devices.FirstOrDefault(x => x.Key == key);
            if (d == null) return;
            string oldName = d.Name;
            change(d);
            d.Name = (d.Name ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (d.Name == "") d.Name = oldName;
            if (d.Name.Length > 60) d.Name = d.Name.Substring(0, 60);
            Save(d, DateTime.UtcNow);
        }
    }

    internal Discovery Discover()
    {
        var result = new Discovery();
        if (BatteryReader.Present())
            result.Found.Add(new DeviceReading { Key = TrackedDevice.AmKey, Name = "AM Infinity 8K", Source = "Angry Miao",
                Kind = DeviceKind.Mouse, Connected = true });
        foreach (IBatterySource source in sources)
        {
            try { result.Found.AddRange(source.Read(result.Others)); }
            catch (Exception ex) { Journal.Failure("discover:" + source.Prefix, ex); }
        }
        var names = result.Found.Select(f => f.Name).ToList();
        // A Bluetooth name is kept even when another device already uses it: two pads are often both "Xbox Wireless Controller".
        var others = result.Others.Distinct().Where(o => !names.Any(n =>
            (n.StartsWith("AM Infinity") && o.StartsWith("AM INFINITY"))
            || (o.IndexOf("(Bluetooth", StringComparison.OrdinalIgnoreCase) < 0 && o.StartsWith(n, StringComparison.OrdinalIgnoreCase)))).OrderBy(o => o).ToList();
        result.Others.Clear();
        result.Others.AddRange(others);
        return result;
    }

    internal List<Notice> Poll(DateTime now, bool force)
    {
        var notices = new List<Notice>();
        foreach (IBatterySource source in sources)
        {
            lock (gate) if (!devices.Any(d => d.Key.StartsWith(source.Prefix))) continue;
            DateTime next;
            if (!force && due.TryGetValue(source, out next) && now < next && (next - now).TotalSeconds <= source.IntervalSeconds) continue;
            due[source] = now.AddSeconds(source.IntervalSeconds);
            List<DeviceReading> readings;
            try { readings = source.Read(null); }
            catch (Exception ex) { Journal.Failure("source:" + source.Prefix, ex); continue; }
            lock (gate)
                foreach (TrackedDevice d in devices.Where(x => x.Key.StartsWith(source.Prefix)))
                    Apply(d, readings.FirstOrDefault(r => r.Key == d.Key), now, notices);
        }
        return notices;
    }

    // Sleep, wake and exit: time without observation must not count as discharge time.
    internal void Break()
    {
        lock (gate) foreach (TrackedDevice d in devices) { d.LastPoll = d.EdgeAt = DateTime.MinValue; d.Direction = 0; }
        due.Clear();
    }

    internal void Close()
    {
        lock (gate) foreach (TrackedDevice d in devices.Where(x => x.Dirty)) Save(d, DateTime.UtcNow);
    }

    internal static void Apply(TrackedDevice d, DeviceReading r, DateTime now, List<Notice> notices)
    {
        bool live = r != null && r.Connected && r.Percent.HasValue;
        int? before = d.Percent;
        bool continuous = live && d.Connected && before.HasValue && d.LastPoll != DateTime.MinValue
            && now > d.LastPoll && (now - d.LastPoll).TotalSeconds <= 180;
        double elapsed = continuous ? (now - d.LastPoll).TotalSeconds : 0;
        d.Connected = live;
        d.Charging = live ? r.Charging : null;
        if (r != null)
        {
            if (r.Percent.HasValue) d.Percent = r.Percent;
            if (r.Health.HasValue) d.Health = r.Health;
            if (r.Cycles.HasValue) d.Cycles = r.Cycles;
            if (!live && r.LastSeen.HasValue && r.LastSeen > d.LastSeen) d.LastSeen = r.LastSeen.Value;
        }
        if (live) { d.LastSeen = now; d.LastPoll = now; d.Dirty = true; }
        else d.LastPoll = DateTime.MinValue;

        if (r != null) d.Approximate = r.Approximate;
        if (!continuous || d.Approximate) { d.EdgeAt = DateTime.MinValue; d.Direction = 0; }
        else
        {
            int delta = d.Percent.Value - before.Value;
            // More than 20 points between two polls is a battery swap or a corrected reading.
            if (Math.Abs(delta) > 20) { d.EdgeAt = DateTime.MinValue; d.Direction = 0; }
            else
            {
                UsageStats.Add(d.Key, Math.Max(0, -delta), delta <= 0 && d.Charging != true ? elapsed : 0,
                    Math.Max(0, delta), delta > 0 || d.IsCharging ? elapsed : 0);
                if (delta != 0)
                {
                    int direction = Math.Sign(delta);
                    if (d.EdgeAt != DateTime.MinValue && direction == d.Direction)
                        (direction < 0 ? d.Drain : d.Charge).Learn(Math.Abs(delta), (now - d.EdgeAt).TotalSeconds);
                    d.EdgeAt = now;
                    d.Direction = direction;
                }
            }
        }

        if (live) Notify(d, continuous ? before : null, notices);
        Sample(d, now);
        if (d.Dirty && !StateStore.ReadOnly && (before != d.Percent || (now - d.SavedAt).TotalMinutes >= 5)) Save(d, now);
    }

    private static void Notify(TrackedDevice d, int? before, List<Notice> notices)
    {
        int percent = d.Percent.Value;
        if (percent > d.Threshold + 3 || d.Charging == true) d.WarnedAt = 101;
        int level = percent <= Math.Min(10, d.Threshold) ? 10 : percent <= d.Threshold ? d.Threshold : 101;
        if (d.AlertLow && d.Charging != true && level < d.WarnedAt)
        {
            d.WarnedAt = level;
            int? left = d.MinutesLeft;
            notices.Add(new Notice { Key = d.Key, Type = "low", Title = d.Name,
                Text = d.Approximate ? "Низкий заряд" : "Осталось " + percent + "%" + (left.HasValue ? ", " + RuntimeEstimator.Format(left.Value) : "") });
        }
        if (d.AlertFull && percent == 100 && before.HasValue && before < 100)
            notices.Add(new Notice { Key = d.Key, Type = "full", Title = d.Name, Text = d.Approximate ? "Заряд полный" : "Заряжено до 100%" });
    }

    private static void Sample(TrackedDevice d, DateTime now)
    {
        if (AppSettings.Logging < LogMode.Analytics) return;
        bool changed = d.SampledPercent != d.Percent || d.SampledLink != d.Connected || d.SampledCharging != d.Charging;
        if (!changed && (!d.Connected || (now - d.SampledAt).TotalMinutes < 5)) return;
        d.SampledAt = now;
        d.SampledPercent = d.Percent;
        d.SampledLink = d.Connected;
        d.SampledCharging = d.Charging;
        Journal.Event("device_sample", "key", d.Key, "pct", d.Percent, "connected", d.Connected, "charging", d.Charging);
    }
}

// Monthly totals. Detailed logs live for two weeks, while battery wear shows over months.
internal static class UsageStats
{
    internal sealed class Month
    {
        internal string Name; // yyyyMM
        internal double Drop, DropSeconds, Rise, RiseSeconds;
        internal double? PerHour { get { return Drop >= 5 && DropSeconds >= 1800 ? (double?)(Drop * 3600 / DropSeconds) : null; } }
    }

    private const string FileName = "usage.txt";
    private static readonly object gate = new object();
    private static Dictionary<string, double[]> data;
    private static DateTime savedAt;

    private static void Load()
    {
        if (data != null) return;
        data = new Dictionary<string, double[]>();
        foreach (var pair in StateStore.Load(FileName))
        {
            string[] parts = pair.Value.Split(';');
            var values = new double[4];
            bool ok = parts.Length == 4 && pair.Key.IndexOf('|') == 6;
            for (int i = 0; ok && i < 4; i++)
                ok = double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) && values[i] >= 0;
            if (ok) data[pair.Key] = values;
        }
    }

    internal static void Add(string key, int drop, double dropSeconds, int rise, double riseSeconds)
    {
        if (StateStore.ReadOnly || (drop == 0 && dropSeconds == 0 && rise == 0 && riseSeconds == 0)) return;
        lock (gate)
        {
            Load();
            string id = DateTime.Now.ToString("yyyyMM", CultureInfo.InvariantCulture) + "|" + key;
            double[] v;
            if (!data.TryGetValue(id, out v)) data[id] = v = new double[4];
            v[0] += drop; v[1] += dropSeconds; v[2] += rise; v[3] += riseSeconds;
            if ((DateTime.UtcNow - savedAt).TotalMinutes >= 5) Flush();
        }
    }

    internal static void Flush()
    {
        lock (gate)
        {
            if (data == null || StateStore.ReadOnly) return;
            savedAt = DateTime.UtcNow;
            var fields = new List<object>();
            foreach (var pair in data.OrderBy(x => x.Key))
            {
                fields.Add(pair.Key);
                fields.Add(string.Join(";", pair.Value.Select(x => Math.Round(x).ToString(CultureInfo.InvariantCulture))));
            }
            StateStore.Save(FileName, fields.ToArray());
        }
    }

    internal static List<Month> For(string key)
    {
        lock (gate)
        {
            Load();
            return data.Where(x => x.Key.Substring(7) == key).OrderBy(x => x.Key).Select(x => new Month { Name = x.Key.Substring(0, 6),
                Drop = x.Value[0], DropSeconds = x.Value[1], Rise = x.Value[2], RiseSeconds = x.Value[3] }).ToList();
        }
    }
}
