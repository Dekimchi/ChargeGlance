using System;

internal sealed class BatteryMonitor
{
    private readonly ConnectionCache cache = new ConnectionCache();
    private readonly DockSwapCorrector swaps = new DockSwapCorrector();
    private readonly RuntimeEstimator mouse = new RuntimeEstimator(false);
    private readonly RuntimeEstimator dock = new RuntimeEstimator(true);
    private BatteryStatus previous;
    private DateTime sampled, reported, errorSince;
    private string failure;
    private int polls, failed, retries, worstMs, repeated;
    private long totalMs;
    private int switchRequested;

    internal void RequestCellSwitch() { System.Threading.Interlocked.Exchange(ref switchRequested, 1); }

    internal BatteryStatus Read(bool forceRate)
    {
        BatteryStatus s = BatteryReader.Read(forceRate || cache.RateDue(DateTime.UtcNow));
        Apply(s);
        return s;
    }

    internal void Apply(BatteryStatus s)
    {
        if (System.Threading.Interlocked.Exchange(ref switchRequested, 0) != 0) swaps.SwitchCells(true);
        swaps.Apply(s);
        if (previous != null && previous.MouseCell != s.MouseCell)
        {
            mouse.End("cell_changed");
            dock.End("cell_changed");
        }
        cache.Apply(s);
        mouse.Observe(s);
        dock.Observe(s);
        if (!StateStore.ReadOnly) { Record(s); Accumulate(s); }
        previous = s;
    }

    // Long-term totals per virtual cell. Discharge is kept per polling rate: 8K drains much faster.
    private void Accumulate(BatteryStatus s)
    {
        BatteryStatus p = previous;
        if (p == null || p.MouseCell != s.MouseCell || s.CellPending || p.CellPending) return;
        double seconds = (s.UpdatedAt - p.UpdatedAt).TotalSeconds;
        if (seconds <= 0 || seconds > 20) return;
        int drop = p.LiveMouse && s.LiveMouse ? p.MousePercent.Value - s.MousePercent.Value : -1;
        if (drop >= 0 && drop <= 5 && s.FreshRate && p.PollingHz == s.PollingHz)
            UsageStats.Add("am-" + s.MouseCell + "@" + s.PollingHz, drop, seconds, 0, 0);
        int rise = p.LiveDock && s.LiveDock && p.DockCharging ? s.DockPercent.Value - p.DockPercent.Value : -1;
        if (rise >= 0 && rise <= 5) UsageStats.Add("am-" + s.DockCell, 0, 0, rise, seconds);
    }

    internal void Break(string reason)
    {
        mouse.End(reason);
        if (reason != "rate_changed") dock.End(reason);
        cache.InvalidateRate();
        sampled = DateTime.MinValue;
    }

    internal void Close()
    {
        mouse.End("exit");
        dock.End("exit");
        DateTime now = DateTime.UtcNow;
        cache.Flush(now);
        swaps.Flush(now);
        Summary(now);
    }

    private void Summary(DateTime now)
    {
        if (polls > 0 && AppSettings.Logging >= LogMode.Analytics)
            Journal.Event("poll_summary", "polls", polls, "failed", failed, "retries", retries,
                "total_ms", totalMs, "max_ms", worstMs);
        polls = failed = retries = worstMs = 0;
        totalMs = 0;
        reported = now;
    }

    private void Record(BatteryStatus s)
    {
        DateTime now = s.UpdatedAt;
        string error = s.Failure ?? s.RateFailure;
        if (AppSettings.Logging < LogMode.Analytics)
        {
            Summary(now);
            sampled = DateTime.MinValue;
        }
        else
        {
            if (reported == DateTime.MinValue) reported = now;
            polls++;
            if (error != null) failed++;
            totalMs += s.DurationMs;
            worstMs = Math.Max(worstMs, (int)s.DurationMs);
            retries += Math.Max(0, s.Attempts - 1);
            if ((now - reported).TotalSeconds >= 60) Summary(now);
        }

        // A poll that skipped the rate request cannot confirm rate recovery.
        if (error != null)
        {
            if (failure != error || (now - errorSince).TotalSeconds >= 60)
            {
                Journal.Event("hid_failed", "poll_id", s.PollId, "stage", error, "code", s.NativeError,
                    "attempts", s.Attempts, "ms", s.DurationMs, "prior_repeats", repeated);
                errorSince = now;
                repeated = 0;
            }
            else repeated++;
            failure = error;
        }
        else if (failure != null && (s.RawHz.HasValue || previous == null || previous.Failure != null))
        {
            Journal.Event("hid_recovered", "stage", failure, "prior_repeats", repeated);
            failure = null;
            repeated = 0;
        }
        bool link = previous == null || previous.DeviceFound != s.DeviceFound || previous.MouseOnline != s.MouseOnline;
        bool rate = previous == null || previous.PollingHz != s.PollingHz || previous.FreshRate != s.FreshRate;
        bool changed = link || rate || previous.MouseCell != s.MouseCell || previous.CellPending != s.CellPending
            || previous.RawMouse != s.RawMouse || previous.RawDock != s.RawDock
            || previous.DockSource != s.DockSource || previous.Failure != s.Failure;
        if (link) Journal.Event("link_changed", "found", s.DeviceFound, "online", s.MouseOnline);
        if (rate) Journal.Event("rate_changed", "hz", s.PollingHz, "source", s.RateSource, "fresh", s.FreshRate);
        if (s.DockFull && previous != null && previous.LiveDock && previous.DockCharging)
            Journal.Event("dock_full", "poll_id", s.PollId);
        if (AppSettings.Logging < LogMode.Analytics || (!changed && AppSettings.Logging != LogMode.Debug
            && (now - sampled).TotalSeconds < 60)) return;
        sampled = now;
        Journal.Event("battery_sample", "poll_id", s.PollId, "device_found", s.DeviceFound,
            "mouse_online", s.MouseOnline, "mouse_raw_pct", s.RawMouse, "dock_raw_pct", s.RawDock,
            "mouse_display_pct", s.MousePercent, "dock_display_pct", s.DockPercent,
            "mouse_source", s.MouseSource, "mouse_cell", s.CellPending ? null : s.MouseCell,
            "threshold_pct", s.ForecastThreshold, "threshold_minutes", s.ThresholdMinutes,
            "mouse_confidence", s.MouseConfidence, "dock_confidence", s.DockConfidence,
            "dock_source", s.DockSource, "polling_hz", s.PollingHz, "rate_source", s.RateSource,
            "rate_age_s", s.RateAt.HasValue ? (int?)(now - s.RateAt.Value).TotalSeconds : null,
            "mouse_minutes", s.MouseMinutes, "dock_minutes", s.DockMinutes, "error", error,
            "attempts", s.Attempts, "ms", s.DurationMs);
    }
}

// Alerts of AM Infinity. The spare battery is charging by design, so its low level is not an event.
internal sealed class NotificationState
{
    private bool chargingSeen, stallWarned;
    private int warnedAt = 101;
    private DateTime lastPoll, stationary, fastUntil;
    private int? lastDock, lastHz;
    private readonly System.Collections.Generic.Queue<BatteryStatus> recent = new System.Collections.Generic.Queue<BatteryStatus>();

    public void ResetTimers()
    {
        stationary = DateTime.MinValue;
        stallWarned = false;
        recent.Clear();
    }

    private bool FastDrop(BatteryStatus s, DateTime now)
    {
        if (!s.LiveMouse || !s.FreshRate) { recent.Clear(); return false; }
        if (lastHz != s.PollingHz || (recent.Count > 0 && recent.Peek().MousePercent < s.MousePercent)) recent.Clear();
        lastHz = s.PollingHz;
        while (recent.Count > 0 && (now - recent.Peek().UpdatedAt).TotalMinutes > 10) recent.Dequeue();
        recent.Enqueue(s);
        if (now < fastUntil || recent.Peek().MousePercent - s.MousePercent < 5 || !AppSettings.Enabled("fast_drop")) return false;
        fastUntil = now.AddMinutes(10);
        return true;
    }

    private bool Stalled(BatteryStatus s, DateTime now)
    {
        bool charging = s.LiveDock && s.DockCharging;
        if (!charging || lastDock != s.DockPercent || stationary == DateTime.MinValue)
        {
            stationary = now;
            lastDock = charging ? s.DockPercent : null;
            stallWarned = false;
        }
        if (stallWarned || (now - stationary).TotalMinutes < 30 || !AppSettings.Enabled("stalled")) return false;
        stallWarned = true;
        return true;
    }

    internal string Next(BatteryStatus s, DateTime now)
    {
        if (now < s.UpdatedAt || (now - s.UpdatedAt).TotalSeconds > 15) return null;
        if (now < lastPoll || (now - lastPoll).TotalSeconds > 20) ResetTimers();
        lastPoll = now;
        bool fast = FastDrop(s, now), stalled = Stalled(s, now);
        bool full = s.DockFull && chargingSeen;
        chargingSeen = s.Error == null && s.LiveDock && s.DockCharging;
        if (s.LiveMouse)
        {
            int pct = s.MousePercent.Value, threshold = AppSettings.SwapThreshold;
            if (pct > threshold + 2) warnedAt = 101;
            int level = pct <= Math.Min(10, threshold) ? 10 : pct <= threshold ? threshold : 101;
            if (level < warnedAt && AppSettings.Enabled("low_mouse"))
            {
                warnedAt = level;
                return "low_mouse";
            }
        }
        return full && AppSettings.Enabled("dock_full") ? "dock_full" : fast ? "fast_drop" : stalled ? "stalled" : null;
    }

    internal static string Text(string type, BatteryStatus s)
    {
        if (type == "fast_drop") return "Мышь разряжается необычно быстро: осталось " + s.MousePercent + "%";
        if (type == "stalled") return "Запасной аккумулятор не заряжается 30 минут, остановился на " + s.DockPercent + "%";
        if (type == "dock_full") return s.SwapReady ? "Запасной аккумулятор заряжен, можно менять" : "Запасной аккумулятор заряжен";
        string spare = s.DockFull ? "Запасной заряжен, можно менять"
            : s.LiveDock ? "Запасной ещё заряжается: " + s.DockPercent + "%" + (s.DockChargeText == null ? "" : ", до 100% " + s.DockChargeText)
            : "Заряд запасного неизвестен";
        return "Мышь: осталось " + s.MousePercent + "%. " + spare;
    }
}