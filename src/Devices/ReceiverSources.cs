using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// Vendor protocols that answer with an input report. Every request here only reads the charge.

// One HID collection opened for reading replies with a timeout. The queue of a new handle is empty,
// so a reply to someone else's older request cannot be taken for ours.
internal sealed class HidChannel : IDisposable
{
    private const uint Overlapped = 0x40000000;
    private const int Pending = 997;
    private readonly IntPtr handle, readEvent, writeEvent, readState, writeState, buffer;
    private readonly int length;
    private bool reading;

    private HidChannel(IntPtr opened, int inputLength)
    {
        handle = opened;
        length = inputLength;
        readEvent = CreateEvent(IntPtr.Zero, true, false, null);
        writeEvent = CreateEvent(IntPtr.Zero, true, false, null);
        readState = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(State)));
        writeState = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(State)));
        buffer = Marshal.AllocHGlobal(length);
    }

    internal int Error;          // Win32 error of the last failed open, write or read
    internal bool Wrote;
    internal byte[] LastReport;  // last report that arrived, including one the check rejected

    internal static HidChannel Open(HidPort port, bool write)
    {
        int error;
        return Open(port, write, out error);
    }

    internal static HidChannel Open(HidPort port, bool write, out int error)
    {
        IntPtr handle = HidNative.CreateFile(port.Path, HidNative.GENERIC_READ | (write ? HidNative.GENERIC_WRITE : 0),
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero, HidNative.OPEN_EXISTING, Overlapped, IntPtr.Zero);
        if (handle == HidNative.InvalidHandle || handle == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return null; }
        error = 0;
        return new HidChannel(handle, port.Info.InputLength);
    }

    // Null: nothing arrived in time. The read stays posted and is picked up by the next call.
    internal byte[] Read(int milliseconds)
    {
        int count;
        if (!reading)
        {
            Prepare(readState, readEvent);
            if (!ReadFile(handle, buffer, length, IntPtr.Zero, readState))
            {
                Error = Marshal.GetLastWin32Error();
                if (Error != Pending) return null;
            }
            Error = 0; // 997 means the read is waiting, not that it failed
            reading = true;
        }
        if (WaitForSingleObject(readEvent, (uint)Math.Max(0, milliseconds)) != 0) return null;
        reading = false;
        if (!GetOverlappedResult(handle, readState, out count, false) || count <= 0)
        { Error = Marshal.GetLastWin32Error(); return null; }
        Error = 0;
        var report = new byte[count];
        Marshal.Copy(buffer, report, 0, count);
        return report;
    }

    internal bool Write(byte[] report)
    {
        int count;
        IntPtr data = Marshal.AllocHGlobal(report.Length);
        try
        {
            Marshal.Copy(report, 0, data, report.Length);
            Prepare(writeState, writeEvent);
            if (!WriteFile(handle, data, report.Length, IntPtr.Zero, writeState))
            {
                Error = Marshal.GetLastWin32Error();
                if (Error != Pending) { Wrote = false; return false; }
            }
            if (WaitForSingleObject(writeEvent, 1000) != 0) CancelIoEx(handle, writeState);
            // Waits for the cancelled request too: the buffer must outlive it.
            Wrote = GetOverlappedResult(handle, writeState, out count, true);
            if (!Wrote) Error = Marshal.GetLastWin32Error();
            else Error = 0;
            return Wrote;
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    // Sends a request and returns the first report the check accepts.
    internal byte[] Ask(Func<bool> send, Func<byte[], bool> accept, int attempts, int milliseconds)
    {
        LastReport = null;
        for (int i = 0; i < attempts; i++)
        {
            if (!send()) return null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < milliseconds)
            {
                byte[] report = Read((int)(milliseconds - clock.ElapsedMilliseconds));
                if (report == null)
                {
                    if (!reading) break; // the device is gone
                    continue;
                }
                LastReport = report;
                if (accept(report)) return report;
            }
        }
        return null;
    }

    public void Dispose()
    {
        int count;
        if (reading)
        {
            CancelIoEx(handle, readState);
            GetOverlappedResult(handle, readState, out count, true);
        }
        HidNative.CloseHandle(handle);
        HidNative.CloseHandle(readEvent);
        HidNative.CloseHandle(writeEvent);
        Marshal.FreeHGlobal(readState);
        Marshal.FreeHGlobal(writeState);
        Marshal.FreeHGlobal(buffer);
    }

    private static void Prepare(IntPtr state, IntPtr ready)
    {
        ResetEvent(ready);
        Marshal.StructureToPtr(new State { Event = ready }, state, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct State { public IntPtr Internal, InternalHigh; public int Offset, OffsetHigh; public IntPtr Event; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr file, IntPtr data, int length, IntPtr read, IntPtr state);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr file, IntPtr data, int length, IntPtr written, IntPtr state);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(IntPtr file, IntPtr state, out int count, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr file, IntPtr state);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEvent(IntPtr security, bool manual, bool initial, string name);
    [DllImport("kernel32.dll")]
    private static extern bool ResetEvent(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}

internal sealed class HidPort
{
    internal string Path;
    internal HidInfo Info;

    internal static List<HidPort> Find(string filter)
    {
        var result = new List<HidPort>();
        foreach (string path in HidNative.HidPaths(filter))
        {
            IntPtr handle = HidNative.Open(path, 0);
            if (handle == IntPtr.Zero) continue;
            try
            {
                HidInfo info = HidInfo.From(handle);
                if (info != null) result.Add(new HidPort { Path = path, Info = info });
            }
            finally { HidNative.CloseHandle(handle); }
        }
        return result;
    }

    // A device with a known id but another set of channels must still be listed as one without charge.
    internal static void Unread(IEnumerable<HidPort> ports, List<string> others)
    {
        if (others != null) others.AddRange(ports.Select(p => p.Info.Name).Where(n => n != "").Distinct());
    }

    internal bool Is(int page, int usage) { return Info.UsagePage == page && Info.Usage == usage; }

    // Collections of one interface differ only in the collection number and the last part of the instance id.
    internal static string Parent(string path)
    {
        Match m = Regex.Match(path, @"^(.*?)&col[0-9a-f]+#(.*)&[0-9a-f]+#", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Value + "#" + m.Groups[2].Value).ToLowerInvariant() : path.ToLowerInvariant();
    }
}

// Last raw answers. They go into the device survey and show why a charge was not understood.
internal static class ProtocolTrace
{
    private static readonly SortedDictionary<string, string> last = new SortedDictionary<string, string>();

    internal static void Set(string request, byte[] reply)
    {
        Note(request, reply == null ? "нет ответа" : Hex(reply));
    }

    internal static void Note(string request, string text) { lock (last) last[request] = text; }

    internal static string Hex(byte[] report)
    {
        return BitConverter.ToString(report, 0, Math.Min(report.Length, 20)).Replace('-', ' ');
    }

    // Why a charge request produced no accepted reply: the channel, the write, or the raw frame.
    internal static string Outcome(bool opened, int openError, HidChannel channel, byte[] accepted)
    {
        if (!opened) return "канал не открылся, ошибка " + openError;
        if (accepted != null) return Hex(accepted);
        if (channel != null && !channel.Wrote) return "запись не прошла, ошибка " + channel.Error;
        if (channel != null && channel.LastReport != null) return "кадр не принят: " + Hex(channel.LastReport);
        if (channel != null && channel.Error != 0 && channel.Error != 997) return "чтение не удалось, ошибка " + channel.Error;
        return "нет ответа";
    }

    internal static List<string> Lines() { lock (last) return last.Select(p => p.Key + ": " + p.Value).ToList(); }
}

// Mice on Compx receivers: ARDOR GAMING Edge Air Ultra, VGN F1, wireless Redragon and Fantech models.
// The request is a feature report on page FF02, the answer an input report on page FF01.
internal sealed class CompxSource : IBatterySource
{
    internal const byte Link = 0x03, Battery = 0x04;
    private const int Length = 17, Receiver = 0xFA7C, Cable = 0xFA7B;

    public string Prefix { get { return "compx-"; } }
    public int IntervalSeconds { get { return 60; } }

    public List<DeviceReading> Read(List<string> others)
    {
        DeviceReading best = null;
        List<HidPort> ports = HidPort.Find("vid_25a7");
        foreach (HidPort command in ports.Where(p => p.Is(0xFF02, 2) && p.Info.FeatureLength == Length
            && (p.Info.Product == Receiver || p.Info.Product == Cable)))
        {
            HidPort answers = ports.FirstOrDefault(p => p.Info.UsagePage == 0xFF01 && p.Info.InputLength == Length
                && HidPort.Parent(p.Path) == HidPort.Parent(command.Path));
            if (answers == null) continue;
            // The mouse on its cable is another USB device; both share one key.
            var reading = new DeviceReading { Key = Prefix + "fa7c", Name = Name(command.Info.Name), Source = "Приёмник 2,4 ГГц", Kind = DeviceKind.Mouse };
            IntPtr handle = HidNative.Open(command.Path, 0);
            if (handle == IntPtr.Zero) continue;
            try
            {
                using (HidChannel channel = HidChannel.Open(answers, false))
                    if (channel != null) Fill(reading, command.Info.Product == Cable, code => Ask(channel, handle, code));
            }
            finally { HidNative.CloseHandle(handle); }
            if (best == null || (reading.Connected && !best.Connected)) best = reading;
        }
        if (best != null) return new List<DeviceReading> { best };
        HidPort.Unread(ports.Where(p => p.Info.Product == Receiver || p.Info.Product == Cable), others);
        return new List<DeviceReading>();
    }

    private static byte[] Ask(HidChannel channel, IntPtr command, byte code)
    {
        byte[] request = Request(code);
        byte[] reply = channel.Ask(() => HidNative.HidD_SetFeature(command, request, Length), r => IsReply(r, code), 3, 500);
        ProtocolTrace.Set("Compx " + code.ToString("X2"), reply);
        return reply;
    }

    // The receiver repeats the last known charge after the mouse is switched off, so the link is asked first.
    internal static void Fill(DeviceReading reading, bool cable, Func<byte, byte[]> ask)
    {
        if (!cable)
        {
            byte[] link = ask(Link);
            if (link == null || link[2] != 0 || link[6] == 0) return;
        }
        byte[] reply = ask(Battery);
        if (reply == null || reply[2] != 0 || reply[5] < 1 || reply[6] > 100) return;
        bool charging = reply[5] >= 2 && reply[7] != 0;
        if (reply[6] == 0 && !charging) return;
        reading.Connected = true;
        reading.Percent = reply[6];
        reading.Charging = charging;
    }

    internal static byte[] Request(byte code)
    {
        var data = new byte[Length];
        data[0] = 0x08;
        data[1] = code;
        data[16] = (byte)(0x55 - 0x08 - code);
        return data;
    }

    // All 17 bytes, report id included, add up to 55.
    internal static bool IsReply(byte[] report, byte code)
    {
        return report.Length == Length && report[0] == 0x09 && report[1] == code && (byte)report.Sum(b => b) == 0x55;
    }

    private static string Name(string product)
    {
        return product == "" || product.StartsWith("2.4G", StringComparison.OrdinalIgnoreCase) ? "Беспроводная мышь" : product;
    }
}

// ARDOR GAMING keyboards on Evision controllers, connected with a cable. Other brands share the same id
// but use another variant of the request, so the product name is checked.
internal sealed class EvisionSource : IBatterySource
{
    private const int Length = 64;

    public string Prefix { get { return "evision-"; } }
    public int IntervalSeconds { get { return 60; } }

    public List<DeviceReading> Read(List<string> others)
    {
        var result = new List<DeviceReading>();
        List<HidPort> ports = HidPort.Find("vid_320f&pid_5055");
        foreach (HidPort port in ports.Where(p => p.Is(0xFF1C, 0x92) && p.Info.InputLength == Length && p.Info.OutputLength == Length
            && p.Info.Name.StartsWith("ARDOR", StringComparison.OrdinalIgnoreCase)))
        {
            string key = Prefix + BatterySources.Hash(port.Info.Name);
            if (result.Any(r => r.Key == key)) continue;
            byte[] reply, request = Request();
            using (HidChannel channel = HidChannel.Open(port, true))
                reply = channel == null ? null : channel.Ask(() => channel.Write(request), r => IsReply(r, request), 2, 1000);
            ProtocolTrace.Set("Evision 1A", reply);
            if (reply == null) continue;
            result.Add(new DeviceReading { Key = key, Name = port.Info.Name.Replace('_', ' '), Source = "USB", Kind = DeviceKind.Keyboard,
                Connected = true, Percent = reply[8], Charging = reply[9] != 0 });
        }
        // A keyboard without a battery does not answer and stays in the list of devices without charge.
        if (result.Count == 0) HidPort.Unread(ports, others);
        return result;
    }

    // Report 04, sum of the bytes after it, command 1A, six bytes of data expected.
    internal static byte[] Request()
    {
        var data = new byte[Length];
        data[0] = 0x04;
        data[1] = 0x20;
        data[3] = 0x1A;
        data[4] = 0x06;
        return data;
    }

    // The keyboard may first echo the request with a zero level.
    internal static bool IsReply(byte[] report, byte[] request)
    {
        return report.Length >= 10 && report[0] == 0x04 && report[3] == 0x1A && report[7] < 0xFE
            && report[8] >= 1 && report[8] <= 100 && report[9] <= 2 && !report.SequenceEqual(request);
    }
}

// Lunacy Louder. The request is known from other headsets with the same FF90 channel and report 55, but was never
// tried on this model. That is why a search sends nothing: the request starts only after the user adds the device.
internal sealed class LunacySource : IBatterySource
{
    internal const string Warning = "экспериментально: после добавления программа пошлёт запрос заряда от похожих гарнитур, на этой модели он не проверен";
    private const int Length = 64;

    public string Prefix { get { return "lunacy-"; } }
    public int IntervalSeconds { get { return 60; } }

    public List<DeviceReading> Read(List<string> others)
    {
        List<HidPort> ports = HidPort.Find("vid_0d8c&pid_033b");
        HidPort port = Find(0xFF90);
        if (port == null)
        {
            HidPort.Unread(ports, others);
            return new List<DeviceReading>();
        }
        var reading = new DeviceReading { Key = Prefix + "033b", Name = port.Info.Name, Source = "Приёмник 2,4 ГГц", Kind = DeviceKind.Headset,
            Note = Warning };
        if (others == null) Fill(reading, Ask(port));
        return new List<DeviceReading> { reading };
    }

    // Read-only survey: feature and input reports, then two seconds of listening. Nothing is written to the headset.
    internal static void Observe(StringBuilder text)
    {
        List<HidPort> ports = HidPort.Find("vid_0d8c&pid_033b");
        if (ports.Count == 0) return;
        text.AppendLine("Lunacy Louder, только чтение:");
        foreach (HidPort port in ports.OrderBy(p => DeviceSurvey.Interface(p.Path)))
        {
            text.AppendLine("  " + DeviceSurvey.Interface(port.Path));
            ReadKnown(text, port);
        }
        Listen(text, ports);
        text.AppendLine();
    }

    private static void ReadKnown(StringBuilder text, HidPort port)
    {
        IntPtr handle = HidNative.Open(port.Path, 0);
        if (handle == IntPtr.Zero)
        {
            text.AppendLine("    не открылось, ошибка " + Marshal.GetLastWin32Error());
            return;
        }
        IntPtr preparsed = IntPtr.Zero;
        try
        {
            if (!HidNative.HidD_GetPreparsedData(handle, out preparsed))
            {
                text.AppendLine("    описание недоступно");
                return;
            }
            if (port.Info.FeatureLength > 0)
                foreach (byte id in ReportIds(preparsed, 2))
                    text.AppendLine("    feature " + id + ": " + ReadReport(handle, id, port.Info.FeatureLength, true));
            if (port.Info.InputLength > 0)
                foreach (byte id in ReportIds(preparsed, 0))
                    text.AppendLine("    вход " + id + ": " + ReadReport(handle, id, port.Info.InputLength, false));
        }
        finally
        {
            if (preparsed != IntPtr.Zero) HidNative.HidD_FreePreparsedData(preparsed);
            HidNative.CloseHandle(handle);
        }
    }

    private static List<byte> ReportIds(IntPtr preparsed, int type)
    {
        var ids = new List<byte>();
        ushort count = 256;
        var raw = new byte[count * 72];
        if (HidNative.HidP_GetValueCaps(type, raw, ref count, preparsed) == HidNative.HidpSuccess)
            for (int i = 0; i < count; i++)
            {
                byte id = raw[i * 72 + 2];
                if (!ids.Contains(id)) ids.Add(id);
            }
        if (ids.Count == 0) ids.Add(0);
        ids.Sort();
        return ids;
    }

    private static string ReadReport(IntPtr handle, byte id, int length, bool feature)
    {
        var report = new byte[length];
        report[0] = id;
        bool ok = feature ? HidNative.HidD_GetFeature(handle, report, length) : HidNative.HidD_GetInputReport(handle, report, length);
        if (!ok) return "не прочиталось, ошибка " + Marshal.GetLastWin32Error();
        return Dump(report);
    }

    private static void Listen(StringBuilder text, List<HidPort> ports)
    {
        var channels = new List<HidChannel>();
        var names = new List<string>();
        var heard = new List<List<string>>();
        try
        {
            foreach (HidPort port in ports.Where(p => p.Info.InputLength > 0).OrderBy(p => DeviceSurvey.Interface(p.Path)))
            {
                int error;
                HidChannel channel = HidChannel.Open(port, false, out error);
                names.Add(DeviceSurvey.Interface(port.Path));
                heard.Add(new List<string>());
                channels.Add(channel);
                if (channel == null) heard[heard.Count - 1].Add("канал не открылся, ошибка " + error);
                else channel.Read(0);
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 2000)
            {
                for (int i = 0; i < channels.Count; i++)
                {
                    if (channels[i] == null || heard[i].Count >= 4) continue;
                    byte[] report = channels[i].Read(20);
                    if (report == null) continue;
                    string line = Dump(report);
                    if (!heard[i].Contains(line)) heard[i].Add(line);
                }
            }
        }
        finally
        {
            foreach (HidChannel channel in channels) if (channel != null) channel.Dispose();
        }
        text.AppendLine("  слушали 2 с, без записи:");
        for (int i = 0; i < names.Count; i++)
            text.AppendLine("    " + names[i] + ": " + (heard[i].Count == 0 ? "тишина" : string.Join(" | ", heard[i].ToArray())));
    }

    private static string Dump(byte[] report)
    {
        int end = report.Length;
        while (end > 1 && report[end - 1] == 0) end--;
        return BitConverter.ToString(report, 0, end).Replace('-', ' ');
    }

    private static HidPort Find(int page)
    {
        return HidPort.Find("vid_0d8c&pid_033b").FirstOrDefault(p => p.Is(page, 1) && p.Info.InputLength == Length
            && p.Info.OutputLength == Length && p.Info.Name.StartsWith("Lunacy", StringComparison.OrdinalIgnoreCase));
    }

    // FF90 stayed silent after a successful write. FF82 is the collection that declares an output report.
    private static byte[] Ask(HidPort status)
    {
        byte[] reply = Exchange(status, null, Request(), "Lunacy 55 65");
        if (reply != null) return reply;
        HidPort command = Find(0xFF82);
        return command == null ? null : Exchange(command, status, Command(), "Lunacy 41 65");
    }

    private static byte[] Exchange(HidPort command, HidPort status, byte[] request, string trace)
    {
        byte[] reply = null;
        int error, listenError = 0;
        HidChannel channel = HidChannel.Open(command, true, out error);
        HidChannel listener = status == null ? null : HidChannel.Open(status, false, out listenError);
        try
        {
            if (channel != null)
            {
                channel.Read(0);
                if (listener != null) listener.Read(0);
                if (channel.Write(request))
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (reply == null && clock.ElapsedMilliseconds < 1500)
                    {
                        reply = Take(channel, request);
                        if (reply == null && listener != null) reply = Take(listener, Request());
                        if (reply == null) System.Threading.Thread.Sleep(20);
                    }
                }
            }
            if (channel != null && channel.LastReport == null && listener != null) channel.LastReport = listener.LastReport;
            ProtocolTrace.Note(trace, ProtocolTrace.Outcome(channel != null, error, channel, reply));
            if (status != null && listener == null) ProtocolTrace.Note("Lunacy FF90", "канал ответа не открылся, ошибка " + listenError);
        }
        finally
        {
            if (channel != null) channel.Dispose();
            if (listener != null) listener.Dispose();
        }
        return reply;
    }

    private static byte[] Take(HidChannel channel, byte[] request)
    {
        byte[] report = channel.Read(30);
        if (report == null) return null;
        channel.LastReport = report;
        return IsReply(report, request) ? report : null;
    }

    internal static byte[] Request()
    {
        return Request(0x55);
    }

    internal static byte[] Command()
    {
        return Request(0x41);
    }

    private static byte[] Request(byte report)
    {
        var data = new byte[Length];
        data[0] = report;
        data[1] = 0x65;
        data[2] = 0x01;
        return data;
    }

    internal static bool IsReply(byte[] report, byte[] request)
    {
        return report.Length >= 4 && request.Length > 0 && report[0] == request[0] && report[1] == 0x65
            && !report.SequenceEqual(request);
    }

    // State: 0 external power, 2 on battery, 3 charging, 4 full, 1A headset asleep or out of range.
    internal static void Fill(DeviceReading reading, byte[] reply)
    {
        if (reply == null || reply[2] < 1 || reply[2] > 100) return;
        if (reply[3] != 0 && reply[3] != 2 && reply[3] != 3 && reply[3] != 4) return;
        reading.Connected = true;
        reading.Percent = reply[2];
        reading.Charging = reply[3] != 2;
    }
}
