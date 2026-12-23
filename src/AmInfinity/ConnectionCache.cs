using System;
using System.Globalization;

internal sealed class ConnectionCache
{
    private const string FileName = "mouse-cache.txt";
    private int? percent, hz;
    private DateTime seen, rateAt, attemptAt, savedAt;
    private bool dirty, connected;

    internal ConnectionCache()
    {
        var data = StateStore.Load(FileName);
        percent = StateStore.Number(data, "percent", 1, 100);
        seen = StateStore.Timestamp(data, "seenUtc");
        if (seen == DateTime.MinValue)
        {
            // v1.0 stored local wall-clock ticks, with no measurement time for Hz.
            DateTime local = StateStore.Timestamp(data, "ticks");
            if (local != DateTime.MinValue) seen = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
        }
        if (seen == DateTime.MinValue || seen > DateTime.UtcNow) percent = null;
        hz = StateStore.Number(data, "pollingHz", 125, 8000);
        rateAt = StateStore.Timestamp(data, "rateUtc");
    }

    internal bool RateDue(DateTime now)
    {
        if (!connected || now < rateAt || now < attemptAt) return true;
        return (now - rateAt).TotalSeconds >= 30 && (now - attemptAt).TotalSeconds >= 5;
    }

    internal void InvalidateRate()
    {
        rateAt = attemptAt = DateTime.MinValue;
        hz = null;
        dirty = true;
    }

    internal void Apply(BatteryStatus s)
    {
        DateTime now = s.UpdatedAt;
        bool changed = false;
        connected = s.LiveMouse;
        if (connected)
        {
            changed = percent != s.MousePercent;
            percent = s.MousePercent;
            seen = now;
            dirty = true;
        }
        else
        {
            s.MouseOnline = false;
            s.MousePercent = percent;
            s.MouseFromCache = percent.HasValue;
            rateAt = DateTime.MinValue;
        }
        if (percent.HasValue) s.LastMouseReadAt = seen;
        if (s.RateRequested) attemptAt = now;
        if (s.RawHz.HasValue)
        {
            changed |= hz != s.RawHz;
            hz = s.RawHz;
            rateAt = now;
            dirty = true;
        }
        s.PollingHz = hz;
        if (rateAt != DateTime.MinValue) s.RateAt = rateAt;
        if (changed || (now - savedAt).TotalMinutes >= 3) Flush(now);
    }

    internal void Flush(DateTime now)
    {
        if (!dirty) return;
        savedAt = now;
        dirty = !StateStore.Save(FileName, "percent", percent, "seenUtc", seen.Ticks,
            "pollingHz", hz, "rateUtc", rateAt.Ticks);
    }

    public static string FormatLastRead(DateTime? at)
    {
        if (!at.HasValue || at.Value == DateTime.MinValue) return null;
        DateTime local = at.Value.ToLocalTime();
        return local.ToString(local.Date == DateTime.Today ? "HH:mm"
            : local < DateTime.Today.AddDays(-30) ? "dd.MM.yyyy" : "dd.MM HH:mm", CultureInfo.InvariantCulture);
    }
}
