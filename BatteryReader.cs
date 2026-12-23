using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class BatteryStatus
{
    public bool DeviceFound;
    public bool MouseOnline;
    public int? MousePercent;
    public int? DockPercent;
    public int? PollingHz;
    public string Error;
    public DateTime UpdatedAt;
    public DateTime? LastMouseReadAt;
    public string MouseRuntimeText;
    public string DockChargeText;
    public bool MouseFromCache;
    public int? RawMouse, RawDock, RawHz;
    public DateTime? RateAt;
    public bool RateRequested;
    public bool DockEstimated, DockUnconfirmed;
    public int? MouseMinutes, DockMinutes;
    public int? ThresholdMinutes;
    public int ForecastThreshold;
    public string MouseConfidence, DockConfidence;
    public string MouseCell;
    public bool CellPending;
    public string DockCell { get { return MouseCell == null ? null : MouseCell == "A" ? "B" : "A"; } }
    public string MouseSource { get { return MouseFromCache ? "cache" : LiveMouse ? "hid" : "unknown"; } }
    public int Attempts, NativeError;
    public string Failure, RateFailure;
    public long DurationMs;
    public int PollId;
    public bool LiveMouse { get { return MouseOnline && MousePercent.HasValue && !MouseFromCache && Error == null; } }
    public bool LiveDock { get { return DeviceFound && Error == null && !DockEstimated && !DockUnconfirmed && DockPercent.HasValue; } }
    public string DockSource { get { return DockEstimated ? "estimated" : DockUnconfirmed ? "unconfirmed" : LiveDock ? "hid" : "unknown"; } }
    public string RateSource { get { return RawHz.HasValue ? "hid" : PollingHz.HasValue ? "cache" : "unknown"; } }
    public bool FreshRate { get { return RateAt.HasValue && UpdatedAt >= RateAt && (UpdatedAt - RateAt.Value).TotalSeconds <= 60; } }

    public bool DockCharging
    {
        get { return !DockUnconfirmed && DockPercent.HasValue && DockPercent.Value < 100; }
    }

    public bool DockFull
    {
        get { return LiveDock && DockPercent.Value == 100; }
    }

    public bool SwapReady
    {
        get
        {
            return LiveMouse
                && MousePercent.Value <= AppSettings.SwapThreshold
                && DockFull;
        }
    }
}

internal static class BatteryReader
{
    public const ushort VendorId = 0x3151;
    public const ushort ProductId = 0x5007;
    private const string PathFilter = "vid_3151&pid_5007";
    private const int ReportLength = 65;
    private const byte PollCommand = 0xF7;
    private const byte StatusReportId = 0xF7;
    private const int ConfirmJump = 15;
    private const string MutexName = "Local\\ChargeGlance.HID";
    private static string cachedPath;
    private static int nextId;
    [ThreadStatic] private static string operationError;
    [ThreadStatic] private static int nativeError;
    private static int? lastGoodMousePercent;
    private static int? lastGoodDockPercent;

    public static bool SetPollingHz(int hz)
    {
        byte code;
        if (hz == 1000)
        {
            code = 0x01;
        }
        else if (hz == 8000)
        {
            code = 0x81;
        }
        else
        {
            return false;
        }

        using (var gate = new Mutex(false, MutexName))
        {
            if (!Enter(gate)) return false;
            try
            {
                operationError = null;
                nativeError = 0;
                bool ok = SetPollingHzLocked(code);
                if (!ok) Journal.Event("rate_failed", "target_hz", hz, "stage", operationError ?? "verify", "code", nativeError);
                return ok;
            }
            finally { gate.ReleaseMutex(); }
        }
    }

    private static bool Enter(Mutex gate)
    {
        try { return gate.WaitOne(3500); }
        catch (AbandonedMutexException) { cachedPath = null; return true; }
    }

    private static void Failed(string stage, bool native)
    {
        nativeError = native ? Marshal.GetLastWin32Error() : 0;
        operationError = stage;
    }

    private static bool SetPollingHzLocked(byte code)
    {
        string path = FindControlCollection();
        if (path == null)
        {
            Failed("missing", false);
            return false;
        }

        IntPtr handle = HidNative.CreateFile(
            path,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            HidNative.OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (handle == HidNative.InvalidHandle || handle == IntPtr.Zero)
        {
            Failed("open", true);
            cachedPath = null;
            return false;
        }

        try
        {
            byte[] options = ReadOptions(handle);
            if (options == null)
            {
                return false;
            }

            if (!WaitStatusFlag(handle, 6, 1, 8))
            {
                return false;
            }
            if (!SendCommand(handle, 0xF6, 0x05))
            {
                return false;
            }
            Thread.Sleep(20);

            byte[] cmd = new byte[ReportLength];
            Array.Copy(options, cmd, ReportLength);
            cmd[0] = 0x00;
            cmd[1] = 0x53;
            cmd[10] = code;
            cmd[8] = Checksum(cmd);
            if (!HidNative.HidD_SetFeature(handle, cmd, cmd.Length))
            {
                Failed("write_options", true);
                return false;
            }

            if (!WaitStatusFlag(handle, 1, 1, 10) || !SendCommand(handle, 0xFC, 0x00)) return false;
            Thread.Sleep(40);

            byte[] verify = ReadOptions(handle);
            return verify != null && verify[10] == code;
        }
        catch (Exception ex)
        {
            Journal.Failure("set_rate", ex);
            return false;
        }
        finally
        {
            ReleaseRelay(handle);
            HidNative.CloseHandle(handle);
        }
    }

    public static BatteryStatus Read()
    {
        return Read(true);
    }

    public static BatteryStatus Read(bool includePollingHz)
    {
        int id = Interlocked.Increment(ref nextId);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        BatteryStatus result;
        try
        {
            using (var gate = new Mutex(false, MutexName))
            {
                if (!Enter(gate))
                    result = new BatteryStatus { Error = "Док занят", Failure = "busy" };
                else
                {
                    try { result = ReadLocked(includePollingHz, id); }
                    finally { gate.ReleaseMutex(); }
                }
            }
        }
        catch (Exception ex)
        {
            Journal.Failure("read", ex);
            result = new BatteryStatus { Error = "Ошибка чтения", Failure = "exception" };
        }
        result.UpdatedAt = DateTime.UtcNow;
        result.PollId = id;
        result.DurationMs = timer.ElapsedMilliseconds;
        result.RawMouse = result.MousePercent;
        result.RawDock = result.DockPercent;
        result.RawHz = result.PollingHz;
        result.RateRequested = includePollingHz && result.MouseOnline && result.Error == null;
        return result;
    }

    private static BatteryStatus ReadLocked(bool includePollingHz, int id)
    {
        BatteryStatus status = new BatteryStatus();
        status.UpdatedAt = DateTime.UtcNow;
        operationError = null;
        nativeError = 0;

        string path = FindControlCollection();
        if (path == null)
        {
            status.DeviceFound = false;
            status.Failure = operationError ?? "missing";
            status.NativeError = nativeError;
            status.Error = operationError == null ? "Док не найден" : "Ошибка поиска дока";
            return status;
        }

        status.DeviceFound = true;
        IntPtr handle = HidNative.CreateFile(
            path,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            HidNative.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle == HidNative.InvalidHandle || handle == IntPtr.Zero)
        {
            status.NativeError = Marshal.GetLastWin32Error();
            status.Failure = "open";
            cachedPath = null;
            status.Error = "Не удалось открыть док";
            return status;
        }

        try
        {
            BatteryStatus pending = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                BatteryStatus candidate = ReadStatusReport(handle, status.UpdatedAt);
                status.Attempts = attempt + 1;
                bool confirm = candidate != null && NeedsConfirm(candidate)
                    && (pending == null || !SameCharge(pending, candidate));
                if (AppSettings.Logging == LogMode.Debug)
                    Journal.Event("hid_attempt", "poll_id", id, "attempt", attempt + 1,
                        "result", candidate == null ? operationError : confirm ? "confirm" : "accepted",
                        "mouse", candidate == null ? null : candidate.MousePercent,
                        "dock", candidate == null ? null : candidate.DockPercent);
                if (candidate == null)
                {
                    Thread.Sleep(40);
                    continue;
                }

                if (confirm)
                {
                    Failed("unconfirmed_jump", false);
                    pending = candidate;
                    Thread.Sleep(40);
                    continue;
                }

                AcceptCharge(candidate);
                candidate.Attempts = attempt + 1;
                candidate.Error = null;
                if (includePollingHz && candidate.MouseOnline)
                {
                    operationError = null;
                    nativeError = 0;
                    candidate.PollingHz = ReadPollingHz(handle);
                    if (!candidate.PollingHz.HasValue)
                    {
                        candidate.RateFailure = operationError ?? "unknown_rate";
                        candidate.NativeError = nativeError;
                    }
                }
                return candidate;
            }

            status.Error = "Нет данных от дока";
            status.Failure = operationError ?? "no_status";
            status.NativeError = nativeError;
            cachedPath = null;
            return status;
        }
        finally
        {
            ReleaseRelay(handle);
            HidNative.CloseHandle(handle);
        }
    }

    private static BatteryStatus ReadStatusReport(IntPtr handle, DateTime updatedAt)
    {
        byte[] poll = new byte[ReportLength];
        poll[0] = 0x00;
        poll[1] = PollCommand;
        if (!HidNative.HidD_SetFeature(handle, poll, poll.Length))
        {
            Failed("set_feature", true);
            return null;
        }

        Thread.Sleep(50);

        byte[] report = new byte[ReportLength];
        report[0] = StatusReportId;
        if (!HidNative.HidD_GetFeature(handle, report, report.Length))
        {
            Failed("get_feature", true);
            return null;
        }

        if (!IsStatusReport(report))
        {
            Failed("invalid_report", false);
            return null;
        }

        BatteryStatus status = new BatteryStatus();
        status.DeviceFound = true;
        status.UpdatedAt = updatedAt;
        ParseReport(report, status);
        if (status.MousePercent.HasValue || !status.MouseOnline)
        {
            return status;
        }
        Failed("invalid_charge", false);
        return null;
    }

    private static bool IsStatusReport(byte[] report)
    {
        if (report == null || report.Length < 12)
        {
            return false;
        }

        // Живой статус: F7 00/01 00 <мышь> 01 <нет мыши> ...
        // Байт 1 у статуса бывает 0 или 1. Ответы реле держат там код команды.
        // Если принять D6 за F7, байт 3 становится флагом 1 и мышь рисуется как 1%.
        if (report[0] != StatusReportId || IsRelayCommand(report[1]))
        {
            return false;
        }
        if (report[5] > 1 || report[10] > 1)
        {
            return false;
        }
        return true;
    }

    private static bool IsRelayCommand(byte value)
    {
        return value == 0xD3
            || value == 0xD6
            || value == 0x53
            || value == 0xF6
            || value == 0xFC
            || value == 0xFE
            || value == 0xF7;
    }

    private static bool NeedsConfirm(BatteryStatus candidate)
    {
        if (candidate.MouseOnline && candidate.MousePercent.HasValue && lastGoodMousePercent.HasValue)
        {
            int delta = candidate.MousePercent.Value - lastGoodMousePercent.Value;
            if (delta < 0)
            {
                delta = -delta;
            }
            if (delta >= ConfirmJump)
            {
                return true;
            }
        }

        if (candidate.DockPercent.HasValue && lastGoodDockPercent.HasValue)
        {
            int delta = candidate.DockPercent.Value - lastGoodDockPercent.Value;
            if (delta < 0)
            {
                delta = -delta;
            }
            if (delta >= ConfirmJump)
            {
                return true;
            }
        }

        if (!candidate.DockPercent.HasValue && lastGoodDockPercent.HasValue)
        {
            return true;
        }

        return false;
    }

    private static bool SameCharge(BatteryStatus left, BatteryStatus right)
    {
        return left.MouseOnline == right.MouseOnline
            && left.MousePercent == right.MousePercent
            && left.DockPercent == right.DockPercent;
    }

    private static void AcceptCharge(BatteryStatus status)
    {
        if (status.MouseOnline && status.MousePercent.HasValue)
        {
            lastGoodMousePercent = status.MousePercent;
        }
        if (status.DockPercent.HasValue)
        {
            lastGoodDockPercent = status.DockPercent;
        }
        else if (!status.MouseOnline)
        {
            lastGoodDockPercent = status.DockPercent;
        }
    }

    private static void ParseReport(byte[] report, BatteryStatus status)
    {
        // Живой отчёт на этой машине: F7 00 00 <мышь> 01 <нет мыши> 01 02 00 00 <док есть> <док>
        status.MousePercent = null;
        status.DockPercent = null;
        bool mouseMissing = report[5] > 0;
        status.MouseOnline = !mouseMissing;
        int mouse = report[3];
        if (!mouseMissing && mouse >= 1 && mouse <= 100)
        {
            status.MousePercent = mouse;
            status.LastMouseReadAt = status.UpdatedAt;
        }

        bool dockPresent = report[10] >= 1;
        int dock = report[11];
        if (dockPresent && dock >= 1 && dock <= 100)
        {
            status.DockPercent = dock;
        }
    }

    private static int? ReadPollingHz(IntPtr handle)
    {
        try
        {
            byte[] reply = ReadOptions(handle);
            if (reply == null)
            {
                return null;
            }
            return MapRateCode(reply[10]);
        }
        catch (Exception ex)
        {
            Journal.Failure("read_rate", ex);
            Failed("rate_exception", false);
            return null;
        }
    }

    private static byte[] ReadOptions(IntPtr handle)
    {
        try
        {
            if (!WaitStatusFlag(handle, 6, 1, 8))
            {
                return null;
            }
            if (!SendCommand(handle, 0xF6, 0x05))
            {
                return null;
            }
            Thread.Sleep(20);

            byte[] cmd = new byte[ReportLength];
            cmd[1] = 0xD3;
            cmd[8] = Checksum(cmd);
            if (!HidNative.HidD_SetFeature(handle, cmd, cmd.Length))
            {
                Failed("request_options", true);
                return null;
            }
            if (!WaitStatusFlag(handle, 1, 1, 10))
            {
                return null;
            }
            if (!SendCommand(handle, 0xFC, 0x00))
            {
                return null;
            }
            Thread.Sleep(20);

            byte[] reply = new byte[ReportLength];
            if (!HidNative.HidD_GetFeature(handle, reply, reply.Length))
            {
                Failed("read_options", true);
                return null;
            }
            if (reply[1] != 0xD3)
            {
                Failed("invalid_options", false);
                return null;
            }
            return reply;
        }
        finally
        {
            ReleaseRelay(handle);
        }
    }

    private static void ReleaseRelay(IntPtr handle)
    {
        try
        {
            SendCommand(handle, 0xF6, 0x00);
        }
        catch (Exception ex)
        {
            Journal.Failure("release_relay", ex);
        }
    }

    private static int? MapRateCode(byte code)
    {
        if (code == 0x08) return 125;
        if (code == 0x04) return 250;
        if (code == 0x02) return 500;
        if (code == 0x01) return 1000;
        if (code == 0x84) return 2000;
        if (code == 0x82) return 4000;
        if (code == 0x81) return 8000;
        return null;
    }

    private static bool WaitStatusFlag(IntPtr handle, int index, byte value, int tries)
    {
        for (int i = 0; i < tries; i++)
        {
            byte[] poll = new byte[ReportLength];
            poll[1] = PollCommand;
            if (HidNative.HidD_SetFeature(handle, poll, poll.Length))
            {
                Thread.Sleep(25);
                byte[] report = new byte[ReportLength];
                report[0] = StatusReportId;
                if (HidNative.HidD_GetFeature(handle, report, report.Length) && report[index] == value)
                {
                    return true;
                }
            }
            Thread.Sleep(20);
        }
        Failed("timeout_flag_" + index, false);
        return false;
    }

    private static bool SendCommand(IntPtr handle, byte command, byte argument)
    {
        byte[] buf = new byte[ReportLength];
        buf[1] = command;
        buf[2] = argument;
        if (HidNative.HidD_SetFeature(handle, buf, buf.Length)) return true;
        Failed("send_" + command.ToString("X2"), true);
        return false;
    }

    private static byte Checksum(byte[] buf)
    {
        int sum = 0;
        for (int i = 1; i <= 7; i++)
        {
            sum += buf[i];
        }
        return (byte)(255 - (sum & 255));
    }

    internal static bool Present()
    {
        return HidNative.HidPaths(PathFilter).Any(IsControlCollection);
    }

    private static string FindControlCollection()
    {
        if (cachedPath != null && IsControlCollection(cachedPath)) return cachedPath;
        cachedPath = HidNative.HidPaths(PathFilter).FirstOrDefault(IsControlCollection);
        return cachedPath;
    }
    private static bool IsControlCollection(string path)
    {
        IntPtr handle = HidNative.CreateFile(
            path,
            0,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            HidNative.OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (handle == HidNative.InvalidHandle || handle == IntPtr.Zero)
        {
            handle = HidNative.CreateFile(
                path,
                HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
                HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
                IntPtr.Zero,
                HidNative.OPEN_EXISTING,
                0,
                IntPtr.Zero);
        }
        if (handle == HidNative.InvalidHandle || handle == IntPtr.Zero)
        {
            return false;
        }

        IntPtr preparsed = IntPtr.Zero;
        try
        {
            HidNative.HIDD_ATTRIBUTES attributes = new HidNative.HIDD_ATTRIBUTES();
            attributes.Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(HidNative.HIDD_ATTRIBUTES));
            if (!HidNative.HidD_GetAttributes(handle, ref attributes))
            {
                return false;
            }
            if (attributes.VendorID != VendorId || attributes.ProductID != ProductId)
            {
                return false;
            }
            if (!HidNative.HidD_GetPreparsedData(handle, out preparsed))
            {
                return false;
            }

            HidNative.HIDP_CAPS caps = new HidNative.HIDP_CAPS();
            caps.Reserved = new ushort[17];
            const int HIDP_STATUS_SUCCESS = 0x00110000;
            return HidNative.HidP_GetCaps(preparsed, ref caps) == HIDP_STATUS_SUCCESS
                && caps.UsagePage == 0xFFFF && caps.Usage == 0x0002 && caps.FeatureReportByteLength == ReportLength;
        }
        finally
        {
            if (preparsed != IntPtr.Zero)
            {
                HidNative.HidD_FreePreparsedData(preparsed);
            }
            HidNative.CloseHandle(handle);
        }
    }
}
