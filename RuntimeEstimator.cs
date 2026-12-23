using System;
using System.Globalization;
using System.Collections.Generic;

// One instance per battery. Only validated, non-overlapping windows train a profile.
internal sealed class RuntimeEstimator
{
    private readonly bool dock;
    private string profile, cycle;
    private DateTime start, last, anchor;
    private int initial, previous, baseline, learnedPoints;
    private double prior, learned;
    private readonly double[] band = new double[5];
    private readonly int[] counts = new int[5];
    private readonly Action<string, double, double, double> replay;
    private readonly Dictionary<string, Dictionary<string,string>> replayModels;

    internal RuntimeEstimator(bool isDock, Action<string, double, double, double> onReplay = null)
    {
        dock = isDock;
        replay = onReplay;
        if (replay != null) replayModels = new Dictionary<string, Dictionary<string,string>>();
    }

    internal static double SpecHoursAtFull(int hz)
    {
        if (hz >= 8000) return 17;
        if (hz >= 1000) return 43 - 26 * Math.Log(hz / 1000.0) / Math.Log(8);
        return 43 + (1000 - hz) / 1000.0 * 7;
    }

    private void LoadProfile(string name, int hz)
    {
        profile = name;
        prior = (dock ? 2.5 : SpecHoursAtFull(hz)) * 36; // seconds per percentage point
        Dictionary<string,string> data;
        if (replay == null) data = StateStore.Load("model-" + name + ".txt");
        else if (!replayModels.TryGetValue(name, out data)) data = new Dictionary<string,string>();
        learnedPoints = StateStore.Number(data, "points", 0, 200) ?? 0;
        string text;
        if (!data.TryGetValue("secondsPerPoint", out text)
            || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out learned)
            || !Plausible(learned))
        {
            learnedPoints = 0;
            learned = prior;
        }
        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] = StateStore.Number(data, "n" + i, 0, 200) ?? 0;
            if (!data.TryGetValue("s" + i, out text) ||
                !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out band[i]) || !Plausible(band[i]))
            {
                counts[i] = 0;
                band[i] = prior;
            }
        }
    }

    private bool Plausible(double seconds)
    {
        return seconds >= prior * 0.15 && seconds <= prior * 4;
    }

    private double SecondsPerPoint()
    {
        double weight = Math.Min(0.8, learnedPoints / (learnedPoints + 10.0));
        return prior + (learned - prior) * weight;
    }

    private static int Overlap(int a, int b, int i)
    {
        return Math.Max(0, Math.Min(Math.Max(a, b), (i + 1) * 20) - Math.Max(Math.Min(a, b), i * 20));
    }

    private double Forecast(int a, int b)
    {
        double seconds = 0;
        for (int i = 0; i < band.Length; i++)
        {
            double weight = Math.Min(.8, counts[i] / (counts[i] + 12.0));
            seconds += Overlap(a, b, i) * ((1 - weight) * SecondsPerPoint() + weight * band[i]);
        }
        return seconds;
    }

    private void Learn(int pct, int points, double seconds)
    {
        learned = (learned * learnedPoints + seconds) / (learnedPoints + points);
        learnedPoints = Math.Min(200, learnedPoints + points);
        var fields = new List<object> { "points", learnedPoints, "secondsPerPoint", learned };
        for (int i = 0; i < band.Length; i++)
        {
            int n = Overlap(baseline, pct, i);
            if (n != 0)
            {
                band[i] = (band[i] * counts[i] + n * seconds / points) / (counts[i] + n);
                counts[i] = Math.Min(200, counts[i] + n);
            }
            fields.Add("n" + i); fields.Add(counts[i]);
            fields.Add("s" + i); fields.Add(band[i]);
        }
        if (replay == null) StateStore.Save("model-" + profile + ".txt", fields.ToArray());
        else
        {
            var model = new Dictionary<string,string>();
            for (int i = 0; i < fields.Count; i += 2)
                model[(string)fields[i]] = Convert.ToString(fields[i+1], CultureInfo.InvariantCulture);
            replayModels[profile] = model;
        }
    }

    internal void End(string reason)
    {
        if (cycle == null) return;
        if (replay == null && AppSettings.Logging >= LogMode.Analytics)
            Journal.Event("cycle_end", "cycle", cycle, "profile", profile, "reason", reason,
                "start_pct", initial, "end_pct", previous, "seconds", (int)(last - start).TotalSeconds);
        cycle = null;
    }

    private void Measure(DateTime now, int pct, string name, int hz)
    {
        if (profile != name)
        {
            End("rate_changed");
            LoadProfile(name, hz);
        }
        int step = (pct - previous) * (dock ? 1 : -1);
        if (cycle != null)
        {
            if (now < last || (now - last).TotalSeconds > (replay == null ? 20 : 90)) End("gap");
            else if (step < 0 || step > 5) End("jump");
        }
        if (cycle == null)
        {
            if (dock && pct == 100) return;
            cycle = Guid.NewGuid().ToString("N");
            initial = baseline = pct;
            anchor = start = now;
            if (replay == null && AppSettings.Logging >= LogMode.Analytics)
                Journal.Event("cycle_start", "cycle", cycle, "profile", profile, "start_pct", pct);
        }
        last = now;
        previous = pct;
        int points = Math.Abs(pct - baseline);
        double seconds = (now - anchor).TotalSeconds;
        if (step > 0 && points >= 2 && seconds >= (dock ? 480 : 1200))
        {
            double observed = seconds / points;
            bool accepted = Plausible(observed);
            // Both forecasts use only data from earlier windows.
            double predicted = Forecast(baseline, pct);
            if (replay != null && accepted) replay(profile, seconds, SecondsPerPoint() * points, predicted);
            if (accepted) Learn(pct, points, seconds);
            if (replay == null && AppSettings.Logging >= LogMode.Analytics)
                Journal.Event("interval", "profile", profile, "cycle", cycle, "points", points,
                    "start_pct", baseline, "end_pct", pct, "seconds", (int)seconds,
                    "predicted_seconds", (int)Math.Round(predicted), "accepted", accepted);
            baseline = pct;
            anchor = now;
        }
        if (dock && pct == 100) End("full");
    }

    internal void Observe(BatteryStatus s)
    {
        bool valid = dock ? s.LiveDock : s.LiveMouse && s.FreshRate && s.PollingHz.HasValue;
        if (!valid)
        {
            End("unavailable");
            return;
        }
        int pct = dock ? s.DockPercent.Value : s.MousePercent.Value;
        int hz = dock ? 0 : s.PollingHz.Value;
        Measure(s.UpdatedAt, pct, dock ? "dock" : hz.ToString(CultureInfo.InvariantCulture), hz);
        if (dock && pct == 100) return;
        if (replay != null) return;
        double seconds = Forecast(pct, dock ? 100 : 0);
        int covered = 0;
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] >= 10) covered += Overlap(pct, dock ? 100 : 0, i);
        string confidence = learnedPoints < 5 ? "низкая" :
            learnedPoints >= 50 && covered >= .75 * (dock ? 100 - pct : pct) ? "высокая" : "средняя";
        int minutes = Math.Max(1, (int)Math.Round(Math.Min(seconds / 60, dock ? 480 : 3360)));
        if (dock)
        {
            s.DockMinutes = minutes;
            s.DockConfidence = confidence;
            s.DockChargeText = Format(minutes);
        }
        else
        {
            s.MouseMinutes = minutes;
            s.MouseConfidence = confidence;
            s.ForecastThreshold = AppSettings.SwapThreshold;
            s.ThresholdMinutes = pct <= s.ForecastThreshold ? 0 :
                Math.Min(minutes, Math.Max(1, (int)Math.Round(Forecast(pct, s.ForecastThreshold) / 60)));
            s.MouseRuntimeText = Format(minutes);
        }
    }

    internal static string Format(int minutes)
    {
        if (minutes >= 600) return "≈ " + Math.Round(minutes / 60.0) + " ч";
        string hours = minutes >= 60 ? (minutes / 60) + " ч" : "";
        string rest = minutes % 60 == 0 ? "" : (minutes % 60) + " мин";
        return "≈ " + (hours + " " + rest).Trim();
    }
}
