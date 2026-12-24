using System;
using System.Threading;

// Requests to the running copy: from a second start and from the installer.
internal static class Signals
{
    internal const string Show = "Local\\ChargeGlanceShow", Exit = "Local\\ChargeGlanceExit";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool AllowSetForegroundWindow(int processId);
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool once = AppDomain.CurrentDomain.FriendlyName.IndexOf("Cli", StringComparison.OrdinalIgnoreCase) >= 0;
        bool install = false;
        bool analyze = false;
        bool replay = false;
        bool devices = false;
        bool survey = false;
        string replayPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].Trim().ToLowerInvariant();
            if (arg == "--once" || arg == "/once")
            {
                once = true;
            }
            else if (arg == "--devices")
            {
                devices = true;
            }
            else if (arg == "--survey")
            {
                survey = true;
            }
            else if (arg == "--analyze")
            {
                analyze = true;
            }
            else if (arg == "--replay")
            {
                analyze = replay = true;
                if (i + 1 < args.Length) replayPath = args[++i];
            }
            else if (arg == "--help" || arg == "/?" || arg == "-h")
            {
                HidNative.AllocConsole();
                Console.WriteLine("ChargeGlance.exe          tray");
                Console.WriteLine("ChargeGlanceCli.exe --once");
                Console.WriteLine("ChargeGlanceCli.exe --devices");
                Console.WriteLine("ChargeGlanceCli.exe --survey");
                Console.WriteLine("ChargeGlanceCli.exe --analyze");
                Console.WriteLine("ChargeGlanceCli.exe --replay [events.jsonl]");
                return;
            }
            else if (arg == "--install" || arg == "/install")
            {
                install = true;
            }
        }

        if (once || analyze || devices || survey)
        {
            StateStore.ReadOnly = true;
            HidNative.AllocConsole();
            if (survey)
            {
                Console.OutputEncoding = System.Text.Encoding.UTF8;
                Console.Write(DeviceSurvey.Text());
                return;
            }
            if (analyze)
            {
                Environment.ExitCode = HistoryReport.Print(Console.Out, replay, replayPath);
                return;
            }
            if (devices) { PrintDevices(); return; }
            AppSettings.Load();
            BatteryStatus status = new BatteryMonitor().Read(true);
            if (!status.DeviceFound)
            {
                Console.WriteLine("device=" + status.Failure);
                Console.WriteLine(status.Error);
                Environment.Exit(2);
            }

            Console.WriteLine("mouse_source=" + (status.MouseFromCache ? "cache" : status.LiveMouse ? "hid" : "unknown"));
            Console.WriteLine("dock_source=" + status.DockSource);
            Console.WriteLine("dock_raw=" + (status.RawDock.HasValue ? status.RawDock.Value.ToString() : "unknown"));
            Console.WriteLine("rate_source=" + status.RateSource);
            Console.WriteLine("mouse_cell=" + (status.CellPending ? "unknown" : status.MouseCell));
            if (status.ThresholdMinutes.HasValue)
            {
                Console.WriteLine("threshold_minutes=" + status.ThresholdMinutes);
                Console.WriteLine("confidence=" + status.MouseConfidence);
            }
            Console.WriteLine("read_ms=" + status.DurationMs);
            if (status.RateFailure != null) Console.WriteLine("rate_error=" + status.RateFailure);
            Console.WriteLine("mouse=" + (status.MousePercent.HasValue ? status.MousePercent.Value.ToString() : "unknown"));
            Console.WriteLine("mouse_online=" + (status.MouseOnline ? "1" : "0"));
            Console.WriteLine("dock=" + (status.DockPercent.HasValue ? status.DockPercent.Value.ToString() : "unknown"));
            if (status.PollingHz.HasValue)
            {
                Console.WriteLine("polling_hz=" + status.PollingHz.Value);
            }
            if (!string.IsNullOrEmpty(status.MouseRuntimeText))
            {
                Console.WriteLine("mouse_remaining=" + status.MouseRuntimeText);
            }
            if (status.DockCharging)
            {
                Console.WriteLine("dock_state=charging");
                if (!string.IsNullOrEmpty(status.DockChargeText))
                {
                    Console.WriteLine("dock_remaining=" + status.DockChargeText);
                }
            }
            else if (status.DockFull)
            {
                Console.WriteLine("dock_state=full");
            }
            if (status.SwapReady)
            {
                Console.WriteLine("swap=ready");
            }
            if (!status.MouseOnline)
            {
                string last = ConnectionCache.FormatLastRead(status.LastMouseReadAt);
                Console.WriteLine("mouse_link=offline");
                if (!string.IsNullOrEmpty(last))
                {
                    Console.WriteLine("mouse_last_read=" + last);
                }
            }
            if (!string.IsNullOrEmpty(status.Error))
            {
                Console.WriteLine("error=" + status.Error);
                Environment.Exit(1);
            }
            return;
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, "Local\\ChargeGlanceTray", out createdNew))
        {
            if (!createdNew)
            {
                // Started again from the Start menu: show the window of the running copy.
                EventWaitHandle show;
                if (EventWaitHandle.TryOpenExisting(Signals.Show, out show))
                    using (show)
                    {
                        Signals.AllowSetForegroundWindow(-1);
                        show.Set();
                    }
                return;
            }

            if (install) TrayApp.SetAutoStart(true);

            AppSettings.Load();
            System.Windows.Forms.Application.EnableVisualStyles();
            Journal.Start();
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, Signals.Show))
                using (var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Signals.Exit))
                using (var tray = new TrayApp())
                {
                    tray.Exited += app.Shutdown;
                    tray.Start();
                    ThreadPool.RegisterWaitForSingleObject(show, delegate { app.Dispatcher.BeginInvoke(new Action(() => tray.Open(null))); }, null, -1, false);
                    ThreadPool.RegisterWaitForSingleObject(exit, delegate { app.Dispatcher.BeginInvoke(new Action(tray.Exit)); }, null, -1, true);
                    app.Run();
                }
            }
            catch (Exception ex)
            {
                Journal.Failure("app", ex);
                throw;
            }
            finally { Journal.Stop(); }
        }
    }

    private static void PrintDevices()
    {
        Discovery found = new DeviceHub().Discover();
        foreach (DeviceReading r in found.Found)
            Console.WriteLine("{0}  {1}  [{2}, {3}]  {4}  {5}{6}", r.Key, r.Name, r.Source, r.Kind,
                r.Percent.HasValue ? (r.Approximate ? "≈" : "") + r.Percent + "%" : "-", r.Connected ? "connected" : "last known",
                r.Charging == true ? ", charging" : "");
        Console.WriteLine("No charge data: " + string.Join(", ", found.Others));
    }
}