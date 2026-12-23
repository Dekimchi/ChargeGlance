using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Threading;
using Microsoft.Win32;

// Owns the tray icon and the poll loop, and hands finished states to the windows.
internal sealed class TrayApp : IDisposable
{
    private const string AppName = "ChargeGlance";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly FieldInfo WindowField = typeof(NotifyIcon).GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo IdField = typeof(NotifyIcon).GetField("id", BindingFlags.NonPublic | BindingFlags.Instance);

    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly NotifyIcon tray;
    private readonly System.Windows.Forms.Timer pollTimer, hoverTimer;
    private readonly ContextMenu menu;
    private readonly AppCommands commands;
    private readonly DeviceHub hub = new DeviceHub();
    private readonly NotificationState notifications = new NotificationState();
    private readonly FlyoutWindow flyout;
    private BatteryMonitor monitor;
    private MainWindow window;
    private AppState state = new AppState();
    private bool menuActive, resumed, suspended, forceNext, refreshBusy, rateBusy, exiting;
    private int pendingHz, outsideTicks;
    private DateTime quietUntil;
    private Icon currentIcon;
    private string iconState;
    private Rectangle lastTrayIconRect = Rectangle.Empty;

    internal event Action Exited;

    public TrayApp()
    {
        commands = new AppCommands { SetRate = ChangePollingRate, SetThreshold = SetThreshold, SetAutoStart = ToggleAutoStart,
            AutoStart = IsAutoStartEnabled, Refresh = Refresh, Open = Open, SwitchCells = SwitchCells, Changed = Publish };

        // NotifyIcon tracks a native menu synchronously on right-button release.
        // Keep the topmost hover window out of that menu's activation cycle.
        menu = new ContextMenu();
        menu.MenuItems.Add("Открыть", delegate { Open(null); }).DefaultItem = true;
        menu.MenuItems.Add("Обновить сейчас", delegate { Refresh(); });
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("Выход", delegate { Exit(); });
        menu.Popup += delegate
        {
            menuActive = true;
            flyout.Hide();
        };
        menu.Collapse += delegate { menuActive = false; };

        flyout = new FlyoutWindow(commands);

        tray = new NotifyIcon { Text = "", ContextMenu = menu };
        tray.MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Right) flyout.Hide(); };
        tray.MouseUp += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Right) menuActive = false; };
        tray.MouseClick += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !menuActive) Open(null);
        };
        tray.MouseMove += delegate
        {
            // After a click the pointer still rests on the icon: do not cover the opened window.
            if (DateTime.UtcNow < quietUntil) return;
            if (!exiting && !menuActive && (Control.MouseButtons & MouseButtons.Right) == 0) ShowFlyout();
        };

        pollTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        pollTimer.Tick += delegate { RefreshStatus(); };
        hoverTimer = new System.Windows.Forms.Timer { Interval = 50 };
        hoverTimer.Tick += OnHoverTick;
        flyout.IsVisibleChanged += delegate { hoverTimer.Enabled = flyout.IsVisible && !exiting; };
        Publish();
    }

    internal void Start()
    {
        hub.Migrate();
        Publish();
        tray.Visible = true;
        pollTimer.Start();
        SystemEvents.PowerModeChanged += OnPowerMode;
        RefreshStatus();
        if (hub.Snapshot().Count == 0) Open(null);
    }

    internal void Open(string key)
    {
        if (exiting) return;
        quietUntil = DateTime.UtcNow.AddSeconds(1.5);
        flyout.Hide();
        if (window == null)
        {
            window = new MainWindow(hub, commands);
            window.Closed += delegate { window = null; };
            window.Update(state);
            window.Show();
        }
        if (window.WindowState == System.Windows.WindowState.Minimized) window.WindowState = System.Windows.WindowState.Normal;
        window.Activate();
        if (key != null) window.ShowDevice(key);
    }

    // ---------- Polling ----------

    private void Refresh()
    {
        forceNext = true;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (!tray.Visible || refreshBusy || rateBusy || exiting || suspended) return;
        refreshBusy = true;
        bool reset = resumed, force = forceNext || reset;
        resumed = forceNext = false;
        ThreadPool.QueueUserWorkItem(delegate
        {
            BatteryStatus am = null;
            var notices = new List<Notice>();
            try
            {
                if (reset) { hub.Break(); if (monitor != null) monitor.Break("sleep"); }
                if (hub.AmTracked)
                {
                    if (monitor == null) monitor = new BatteryMonitor();
                    am = monitor.Read(force);
                }
                else if (monitor != null) { monitor.Close(); monitor = null; }
                notices = hub.Poll(DateTime.UtcNow, force);
            }
            catch (Exception ex)
            {
                Journal.Failure("refresh", ex);
                if (am == null) am = new BatteryStatus { Error = "Ошибка обновления", UpdatedAt = DateTime.UtcNow };
            }
            Post(delegate
            {
                refreshBusy = false;
                if (exiting) { FinishExit(); return; }
                if (suspended || resumed) { RefreshStatus(); return; }
                state.Am = am ?? new BatteryStatus();
                Publish();
                if (am != null) NotifyAm(am);
                foreach (Notice notice in notices) Notify(notice);
                if (pendingHz != 0)
                {
                    int target = pendingHz;
                    pendingHz = 0;
                    ChangePollingRate(target);
                }
                else if (forceNext) RefreshStatus();
            });
        });
    }

    private void Post(Action action)
    {
        ui.BeginInvoke(action);
    }

    // Shows the current state everywhere; also called after a change in the device list or settings.
    private void Publish()
    {
        state = new AppState { Am = state.Am, Devices = hub.Snapshot(), RateBusy = rateBusy || pendingHz != 0 };
        BatteryRow row = state.Tray() ?? new BatteryRow();
        string next = row.Percent + "/" + row.Connected + "/" + row.Threshold;
        if (next != iconState)
        {
            iconState = next;
            Icon previous = currentIcon;
            tray.Icon = currentIcon = TrayIcon.Create(row.Percent, row.Connected, row.Threshold);
            if (previous != null) previous.Dispose();
        }
        flyout.Update(state);
        if (window != null) window.Update(state);
        if (!AppSettings.Saved)
        {
            AppSettings.Saved = true;
            Balloon("Настройки не сохранены на диск", null, ToolTipIcon.Warning);
        }
    }

    private void OnPowerMode(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange) return;
        Post(delegate
        {
            suspended = e.Mode == PowerModes.Suspend;
            notifications.ResetTimers();
            resumed = true;
            pendingHz = 0;
            Journal.Event(suspended ? "suspend" : "resume");
            if (!suspended) RefreshStatus();
        });
    }

    // ---------- Notifications ----------

    private void NotifyAm(BatteryStatus status)
    {
        string type = notifications.Next(status, DateTime.UtcNow);
        if (type == null) return;
        TrackedDevice device = state.AmDevice;
        Notify(new Notice { Key = TrackedDevice.AmKey, Type = type, Title = device == null ? "AM Infinity" : device.Name,
            Text = NotificationState.Text(type, status) });
    }

    private void Notify(Notice notice)
    {
        Balloon(notice.Text, notice.Title, ToolTipIcon.None);
        Journal.Event("notification", "type", notice.Type, "key", notice.Key);
    }

    private void Balloon(string text, string title, ToolTipIcon icon)
    {
        if (tray.Visible) tray.ShowBalloonTip(5000, title ?? "ChargeGlance", text, icon);
    }

    // ---------- Commands ----------

    private void SetThreshold(int value)
    {
        AppSettings.SwapThreshold = value;
        Publish();
        RefreshStatus();
    }

    private void SwitchCells()
    {
        if (monitor == null) return;
        monitor.RequestCellSwitch();
        RefreshStatus();
    }

    private void ChangePollingRate(int hz)
    {
        if (rateBusy || exiting || suspended) return;
        if (refreshBusy) { pendingHz = hz; Publish(); return; }
        rateBusy = true;
        Publish();
        ThreadPool.QueueUserWorkItem(delegate
        {
            bool ok = false;
            try { ok = BatteryReader.SetPollingHz(hz); }
            catch (Exception ex) { Journal.Failure("rate_change", ex); }
            if (monitor != null) monitor.Break("rate_changed");
            Journal.Event("rate_request", "target_hz", hz, "verified", ok);
            Post(delegate
            {
                rateBusy = false;
                if (exiting) { FinishExit(); return; }
                if (!ok) Balloon("Не удалось переключить частоту опроса", null, ToolTipIcon.Warning);
                Publish();
                forceNext = true;
                RefreshStatus();
            });
        });
    }

    internal void Exit()
    {
        if (exiting) return;
        exiting = true;
        pollTimer.Stop();
        hoverTimer.Stop();
        flyout.Hide();
        if (window != null) window.Close();
        tray.Visible = false;
        FinishExit();
    }

    private void FinishExit()
    {
        if (refreshBusy || rateBusy) return;
        if (monitor != null) monitor.Close();
        hub.Close();
        UsageStats.Flush();
        if (Exited != null) Exited();
    }

    // ---------- Popup ----------

    private void ShowFlyout()
    {
        Rectangle rect = GetTrayIconRect();
        if (!exiting && !menuActive && !rect.IsEmpty) flyout.ShowNear(rect);
    }

    private void OnHoverTick(object sender, EventArgs e)
    {
        if (menuActive) return;
        Rectangle rect = GetTrayIconRect();
        bool inside = (!rect.IsEmpty && rect.Contains(Cursor.Position)) || flyout.Covers(Cursor.Position);
        // A short delay lets the cursor cross the gap between the icon and the popup.
        outsideTicks = inside ? 0 : outsideTicks + 1;
        if (outsideTicks >= 4) flyout.Hide();
    }

    private Rectangle GetTrayIconRect()
    {
        try
        {
            NativeWindow owner = WindowField == null || IdField == null ? null : WindowField.GetValue(tray) as NativeWindow;
            if (owner == null) return Rectangle.Empty;
            var identifier = new NotifyIconIdentifier { cbSize = (uint)Marshal.SizeOf(typeof(NotifyIconIdentifier)),
                hWnd = owner.Handle, uID = Convert.ToUInt32(IdField.GetValue(tray)) };
            NativeRect rect;
            if (Shell_NotifyIconGetRect(ref identifier, out rect) != 0) return lastTrayIconRect;
            Rectangle bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (bounds.Width <= 0 || bounds.Height <= 0) return lastTrayIconRect;
            bounds.Inflate(2, 2);
            return lastTrayIconRect = bounds;
        }
        catch (Exception ex)
        {
            Journal.Failure("tray_rect", ex);
            return lastTrayIconRect;
        }
    }

    // ---------- Autostart ----------

    private void ToggleAutoStart(bool enable)
    {
        try { SetAutoStart(enable); }
        catch (Exception ex) { Journal.Failure("autostart_set", ex); }
        bool actual = IsAutoStartEnabled();
        Journal.Event("settings_changed", "autostart", actual);
        if (enable != actual) Balloon("Не удалось изменить автозапуск", null, ToolTipIcon.Warning);
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                return key != null && key.GetValue(AppName) != null;
        }
        catch (Exception ex) { Journal.Failure("autostart_read", ex); return false; }
    }

    internal static void SetAutoStart(bool enable)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
        {
            if (enable) key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
            else key.DeleteValue(AppName, false);
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerMode;
        if (window != null) window.Close();
        flyout.Close();
        tray.Visible = false;
        tray.Dispose();
        pollTimer.Dispose();
        hoverTimer.Dispose();
        menu.Dispose();
        if (currentIcon != null) currentIcon.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect iconLocation);
}
