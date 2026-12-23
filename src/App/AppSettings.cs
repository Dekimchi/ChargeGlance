using System;
using System.Collections.Generic;
using System.Linq;

internal enum LogMode { Off, Normal, Analytics, Debug }

internal static class AppSettings
{
    public const int DefaultSwapThreshold = 25;
    internal const string LowestDevice = "lowest";
    internal static readonly int[] Thresholds = { 10, 15, 20, 25, 30 };
    // Alerts of AM Infinity. Other devices keep their own two switches in DeviceHub.
    internal static readonly string[] AlertKeys = { "low_mouse", "dock_full", "fast_drop", "stalled" };
    internal static readonly string[] AlertNames = { "Заряд мыши ниже порога", "Запасной аккумулятор заряжен",
        "Необычно быстрый расход", "Запасной не заряжается 30 минут" };
    internal static readonly string[] AlertHints = { "Один раз на пороге и ещё раз на 10%. Сообщение подскажет, готов ли запасной.",
        "Когда заряд в доке дошёл до 100%.", "5% и больше за 10 минут на одной частоте опроса.",
        "Возможен плохой контакт в доке или неисправный аккумулятор." };

    private static readonly HashSet<string> alerts = new HashSet<string>();
    private static int swapThreshold = DefaultSwapThreshold;
    private static volatile LogMode mode = LogMode.Analytics;
    private static long debugUntil;
    private static string trayDevice = TrackedDevice.AmKey;
    private static bool devicesReady;
    private static string window = "";
    public static bool Saved = true;

    internal static bool Enabled(string key) { lock (alerts) return alerts.Contains(key); }

    internal static void SetAlert(string key, bool enabled)
    {
        lock (alerts) { if (enabled) alerts.Add(key); else alerts.Remove(key); }
        Save();
        Journal.Event("settings_changed", "alert", key, "enabled", enabled);
    }

    public static LogMode Logging
    {
        get { return DateTime.UtcNow.Ticks < System.Threading.Interlocked.Read(ref debugUntil) ? LogMode.Debug : mode; }
        set
        {
            if (value != LogMode.Debug) mode = value;
            System.Threading.Interlocked.Exchange(ref debugUntil,
                value == LogMode.Debug ? DateTime.UtcNow.AddMinutes(15).Ticks : 0);
            Save();
            Journal.Event("settings_changed", "logging", value.ToString());
        }
    }

    public static int SwapThreshold
    {
        get { return swapThreshold; }
        set
        {
            swapThreshold = Math.Max(5, Math.Min(50, value));
            Save();
            Journal.Event("settings_changed", "swap_threshold", swapThreshold);
        }
    }

    // Key of the device shown on the tray icon, or LowestDevice.
    internal static string TrayDevice
    {
        get { return trayDevice; }
        set { trayDevice = value; Save(); }
    }

    // left;top;width;height;maximized
    internal static string Window
    {
        get { return window; }
        set { if (window == value) return; window = value; Save(); }
    }

    internal static bool DevicesReady
    {
        get { return devicesReady; }
        set { devicesReady = value; Save(); }
    }

    internal static void Load()
    {
        var data = StateStore.Load("settings.txt");
        string text;
        lock (alerts)
        {
            alerts.Clear();
            if (data.TryGetValue("alertsOn", out text)) alerts.UnionWith(text.Split(',').Where(k => AlertKeys.Contains(k)));
            else
            {
                // 1.x bit mask: swap 1, dock_full 2, low_mouse 4, fast_drop 64, stalled 128.
                int old = StateStore.Number(data, "alerts", 0, 511) ?? 15;
                if ((old & 5) != 0) alerts.Add("low_mouse");
                if ((old & 2) != 0) alerts.Add("dock_full");
                if ((old & 64) != 0) alerts.Add("fast_drop");
                if ((old & 128) != 0) alerts.Add("stalled");
            }
        }
        swapThreshold = StateStore.Number(data, "swapThreshold", 5, 50) ?? DefaultSwapThreshold;
        trayDevice = data.TryGetValue("tray", out text) && text != "" ? text : TrackedDevice.AmKey;
        window = data.TryGetValue("window", out text) ? text : "";
        devicesReady = StateStore.Number(data, "devicesReady", 0, 1) == 1;
        LogMode parsed;
        if (data.TryGetValue("logging", out text) && Enum.TryParse(text, true, out parsed)
            && parsed >= LogMode.Off && parsed <= LogMode.Analytics) mode = parsed;
    }

    private static void Save()
    {
        string on;
        lock (alerts) on = string.Join(",", alerts.OrderBy(x => x));
        Saved = StateStore.Save("settings.txt", "swapThreshold", swapThreshold, "logging", mode, "alertsOn", on,
            "tray", trayDevice, "window", window, "devicesReady", devicesReady ? 1 : 0);
    }
}
