using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal enum DeviceKind { Other, Mouse, Keyboard, Headset, Speaker, Gamepad, Phone, Laptop, Ups }

internal sealed class DeviceReading
{
    internal string Key, Name, Source, Note;  // Note: shown in the list of found devices
    internal DeviceKind Kind;
    internal int? Percent, Health, Cycles;
    internal bool? Charging;       // null: the source does not report it
    internal bool Connected;       // false: Percent is the last value known to Windows, if any
    internal bool Approximate;     // Xbox reports only empty / low / medium / full
    internal DateTime? LastSeen;
}

// A source knows one way of reading charge. Adding a vendor protocol means adding one class here.
internal interface IBatterySource
{
    string Prefix { get; }
    int IntervalSeconds { get; }
    // "others" receives names of devices that are visible but do not report a charge.
    List<DeviceReading> Read(List<string> others);
}

internal static class BatterySources
{
    internal static IBatterySource[] All()
    {
        return new IBatterySource[] { new BluetoothSource(), new RazerSource(), new CompxSource(), new EvisionSource(), new LunacySource(),
            new HidBatterySource(), new SystemBatterySource() };
    }

    internal static DeviceKind GuessKind(string name, uint deviceClass)
    {
        string n = (name ?? "").ToLowerInvariant();
        if (Regex.IsMatch(n, "xbox|controller|gamepad|dualsense|dualshock|joy-con")) return DeviceKind.Gamepad;
        if (Regex.IsMatch(n, "iphone|phone(?!s)|galaxy s|pixel \\d|redmi|xiaomi 1")) return DeviceKind.Phone;
        if (Regex.IsMatch(n, "mouse|viper|deathadder|basilisk|naga|orochi|мыш")) return DeviceKind.Mouse;
        if (Regex.IsMatch(n, "keyboard|keychron|blackwidow|клавиат")) return DeviceKind.Keyboard;
        if (Regex.IsMatch(n, "headset|headphone|buds|airpods|wh-|wf-|barracuda|blackshark")) return DeviceKind.Headset;
        uint major = (deviceClass >> 8) & 0x1F, minor = (deviceClass >> 2) & 0x3F;
        if (major == 2) return DeviceKind.Phone;
        if (major == 1) return DeviceKind.Laptop;
        if (major == 4) return minor == 5 || minor == 7 ? DeviceKind.Speaker : DeviceKind.Headset;
        if (major == 5 && (minor & 0x20) != 0) return DeviceKind.Mouse;
        if (major == 5 && (minor & 0x10) != 0) return DeviceKind.Keyboard;
        return DeviceKind.Other;
    }

    internal static string Hash(string text)
    {
        uint hash = 2166136261;
        foreach (char c in text.ToLowerInvariant()) hash = unchecked((hash ^ c) * 16777619);
        return hash.ToString("x8");
    }
}

// Bluetooth and Bluetooth LE: Windows keeps the charge as a device property.
internal sealed class BluetoothSource : IBatterySource
{
    private const int Present = 0x100, ByEnumerator = 1;
    private static readonly Guid Battery = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5");
    private static readonly Guid Link = new Guid("83DA6326-97A6-4088-9453-A1923F573B29");
    private static readonly Guid Names = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private static readonly Guid Container = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C");
    private static readonly Guid Bluetooth = new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A");

    public string Prefix { get { return "bt-"; } }
    public int IntervalSeconds { get { return 15; } }

    private sealed class Group
    {
        internal string Name;
        internal bool Connected, FromRoot, Approximate;
        internal int? Percent;
        internal int Rank = -1;
        internal uint Class;
        internal DateTime? Seen;
    }

    public List<DeviceReading> Read(List<string> others)
    {
        // One physical device has many nodes (LE, hands-free, audio). The container joins them.
        var groups = new Dictionary<Guid, Group>();
        foreach (string enumerator in new[] { "BTHLE", "BTHENUM" })
            foreach (string id in Ids(enumerator))
            {
                int node;
                if (CM_Locate_DevNodeW(out node, id, 0) != 0) continue;
                byte[] raw = Property(node, Container, 2);
                if (raw == null || raw.Length != 16) continue;
                var key = new Guid(raw);
                Group g;
                if (!groups.TryGetValue(key, out g)) groups[key] = g = new Group();
                bool root = id.StartsWith(enumerator + "\\DEV_", StringComparison.OrdinalIgnoreCase);
                bool connected = Flag(Property(node, Link, 15));
                g.Connected |= connected;
                string name = Text(Property(node, Names, 14));
                if (name != null && (g.Name == null || (root && !g.FromRoot))) { g.Name = name; g.FromRoot = root; }
                byte[] type = Property(node, Bluetooth, 4);
                if (type != null && type.Length >= 4 && root) g.Class = BitConverter.ToUInt32(type, 0);
                byte[] seen = Property(node, Bluetooth, 11);
                if (seen != null && seen.Length == 8)
                {
                    long ticks = BitConverter.ToInt64(seen, 0);
                    if (ticks > 0 && ticks < DateTime.UtcNow.ToFileTimeUtc())
                    {
                        DateTime at = DateTime.FromFileTimeUtc(ticks);
                        if (!g.Seen.HasValue || at > g.Seen) g.Seen = at;
                    }
                }
                byte[] charge = Property(node, Battery, 2);
                if (charge == null || charge.Length < 1 || charge[0] > 100) continue;
                // A connected profile wins, then LE: hands-free often rounds or keeps a stale 100%.
                int rank = (connected ? 2 : 0) + (enumerator == "BTHLE" ? 1 : 0);
                if (rank > g.Rank) { g.Rank = rank; g.Percent = charge[0]; }
            }

        FillXboxLevel(groups);

        var result = new List<DeviceReading>();
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in groups.OrderBy(p => p.Value.Approximate ? 1 : 0).ThenBy(p => p.Key))
        {
            Group g = pair.Value;
            if (g.Name == null || !g.FromRoot) continue;
            if (g.Percent.HasValue)
                result.Add(new DeviceReading { Key = Prefix + pair.Key.ToString("N"), Name = Unique(used, g.Name), Source = "Bluetooth",
                    Kind = BatterySources.GuessKind(g.Name, g.Class), Percent = g.Percent, Connected = g.Connected,
                    Approximate = g.Approximate, LastSeen = g.Seen,
                    Note = g.Approximate ? XboxBattery.Note(g.Percent.Value) : null });
            else if (others != null) others.Add(Unique(used, g.Name + " (Bluetooth)"));
        }
        return result;
    }

    // Two pads often share the Windows name. The second one keeps its own row.
    private static string Unique(Dictionary<string, int> used, string name)
    {
        int n;
        used.TryGetValue(name, out n);
        used[name] = n + 1;
        return n == 0 ? name : name + " " + (n + 1);
    }

    // The first Xbox One S revision over Bluetooth has no Windows percentage. XInput still has a coarse level,
    // and it is used only when exactly one such pad and exactly one XInput level are present.
    private static void FillXboxLevel(Dictionary<Guid, Group> groups)
    {
        var silent = groups.Values.Where(g => g.Connected && !g.Percent.HasValue && g.FromRoot && g.Name != null
            && g.Name.IndexOf("xbox", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        int? level = XboxBattery.Match(silent.Count, XboxBattery.Levels());
        if (!level.HasValue) return;
        silent[0].Percent = level;
        silent[0].Approximate = true;
    }

    // Listing for the device survey. A pad without a Windows percentage may still have the coarse Xbox level.
    internal static void Describe(StringBuilder text)
    {
        var source = new BluetoothSource();
        var silent = new List<string>();
        List<DeviceReading> found = source.Read(silent);
        text.AppendLine("Bluetooth:");
        if (found.Count == 0 && silent.Count == 0) text.AppendLine("  устройств нет или Bluetooth выключен");
        foreach (DeviceReading r in found)
            text.AppendLine("  " + r.Name + "  заряд " + (r.Percent.HasValue ? (r.Approximate ? "≈" : "") + r.Percent + "%" : "нет")
                + (r.Connected ? "  на связи" : "  не подключено"));
        foreach (string name in silent)
            text.AppendLine("  " + name + "  заряд Windows не хранит");
    }

    private static string[] Ids(string enumerator)
    {
        int length;
        if (CM_Get_Device_ID_List_SizeW(out length, enumerator, Present | ByEnumerator) != 0 || length <= 1) return new string[0];
        var buffer = new char[length];
        if (CM_Get_Device_ID_ListW(enumerator, buffer, length, Present | ByEnumerator) != 0) return new string[0];
        return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool Flag(byte[] value) { return value != null && value.Length > 0 && value[0] != 0; }

    private static string Text(byte[] value)
    {
        string text = value == null ? "" : Encoding.Unicode.GetString(value).TrimEnd('\0').Trim();
        return text == "" ? null : text;
    }

    private static byte[] Property(int node, Guid group, int id)
    {
        var key = new PropertyKey { Group = group, Id = id };
        int type, size = 0;
        CM_Get_DevNode_PropertyW(node, ref key, out type, null, ref size, 0);
        if (size <= 0) return null;
        var buffer = new byte[size];
        return CM_Get_DevNode_PropertyW(node, ref key, out type, buffer, ref size, 0) == 0 ? buffer : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Group; public int Id; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out int length, string filter, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, int length, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out int node, string id, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(int node, ref PropertyKey key, out int type, byte[] buffer, ref int size, int flags);
}

// Xbox controllers report four battery grades. The percentage is only a stand-in for the tray icon.
internal static class XboxBattery
{
    private const int Success = 0, Gamepad = 0, Alkaline = 2, NiMh = 3;
    private static readonly int[] Percents = { 5, 20, 55, 100 };
    private static readonly string[] Grades = { "пустой", "низкий", "средний", "полный" };

    [StructLayout(LayoutKind.Sequential)]
    private struct Battery { public byte Type; public byte Level; }

    [DllImport("xinput1_4.dll")]
    private static extern int XInputGetState(int index, byte[] state);
    [DllImport("xinput1_4.dll")]
    private static extern int XInputGetBatteryInformation(int index, byte device, out Battery battery);

    internal static int? Percent(int type, int level)
    {
        if ((type != Alkaline && type != NiMh) || level < 0 || level > 3) return null;
        return Percents[level];
    }

    internal static string Note(int percent)
    {
        int at = Array.IndexOf(Percents, percent);
        return at < 0 ? "уровень Xbox" : "уровень Xbox: " + Grades[at];
    }

    internal static int? Match(int silent, List<int> levels)
    {
        return silent == 1 && levels != null && levels.Count == 1 ? levels[0] : (int?)null;
    }

    internal static List<int> Levels()
    {
        var levels = new List<int>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                var state = new byte[16];
                if (XInputGetState(i, state) != Success) continue;
                Battery battery;
                if (XInputGetBatteryInformation(i, Gamepad, out battery) != Success) continue;
                int? percent = Percent(battery.Type, battery.Level);
                if (percent.HasValue) levels.Add(percent.Value);
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return levels;
    }
}

// Razer wireless devices: two read-only queries, charge level and charging flag.
internal sealed class RazerSource : IBatterySource
{
    private const int Length = 91;
    private const byte Ok = 2, NotSupported = 5;
    private static readonly byte[] Transactions = { 0x1F, 0x3F, 0xFF };
    // The same mouse has another product id while it is on the cable.
    private static readonly Dictionary<int, int> Wired = new Dictionary<int, int> {
        { 0x007A, 0x007B }, { 0x007C, 0x007D }, { 0x0086, 0x0088 }, { 0x008F, 0x0090 }, { 0x00A5, 0x00A6 }, { 0x00B6, 0x00B7 }
    };
    private readonly Dictionary<string, byte> transaction = new Dictionary<string, byte>();

    public string Prefix { get { return "razer-"; } }
    public int IntervalSeconds { get { return 60; } }

    public List<DeviceReading> Read(List<string> others)
    {
        var result = new List<DeviceReading>();
        foreach (string path in HidNative.HidPaths("vid_1532"))
        {
            IntPtr handle = HidNative.Open(path, 0);
            if (handle == IntPtr.Zero) continue;
            try
            {
                HidInfo info = HidInfo.From(handle);
                if (info == null || info.FeatureLength != Length) continue;
                byte state;
                int? level = Query(handle, path, 0x80, out state);
                if (state == NotSupported || state == 0) continue; // for example, a charging stand
                int id = info.Product, wireless;
                if (Wired.TryGetValue(id, out wireless)) id = wireless;
                string key = Prefix + id.ToString("x4");
                DeviceReading existing = result.FirstOrDefault(r => r.Key == key);
                if (existing != null && existing.Connected) continue;
                if (existing != null) result.Remove(existing);
                // A sleeping mouse answers with a timeout status or a zero level.
                bool connected = state == Ok && level > 0;
                int? charging = connected ? Query(handle, path, 0x84, out state) : null;
                string name = Regex.Replace(info.Name, "\\s+(Dongle|Receiver)$", "", RegexOptions.IgnoreCase);
                if (name == "") name = "Razer " + id.ToString("X4");
                result.Add(new DeviceReading { Key = key, Name = name, Source = "Razer", Connected = connected,
                    Kind = BatterySources.GuessKind(name, 0),
                    Percent = connected ? (int?)Math.Max(1, (int)Math.Round(level.Value * 100 / 255.0)) : null,
                    Charging = charging.HasValue ? (bool?)(charging.Value == 1) : null });
            }
            finally { HidNative.CloseHandle(handle); }
        }
        return result;
    }

    internal static byte[] Request(byte transactionId, byte command)
    {
        var data = new byte[Length];
        data[2] = transactionId;
        data[6] = 2;       // argument size
        data[7] = 0x07;    // power class
        data[8] = command; // bit 7 set: read
        for (int i = 3; i < 89; i++) data[89] ^= data[i];
        return data;
    }

    private int? Query(IntPtr handle, string path, byte command, out byte state)
    {
        state = 0;
        byte known;
        IEnumerable<byte> ids = transaction.TryGetValue(path, out known) ? new[] { known } : Transactions;
        foreach (byte id in ids)
            for (int attempt = 0; attempt < 3; attempt++)
            {
                byte[] request = Request(id, command), reply = new byte[Length];
                if (!HidNative.HidD_SetFeature(handle, request, Length)) return null;
                Thread.Sleep(60);
                if (!HidNative.HidD_GetFeature(handle, reply, Length)) return null;
                // Synapse uses the same channel: accept only the answer to this query.
                if (reply[2] != id || reply[7] != 0x07 || reply[8] != command || reply[1] < Ok) continue;
                state = reply[1];
                if (state == Ok) { transaction[path] = id; return reply[10]; }
                if (state == NotSupported) return null;
                break;
            }
        return null;
    }
}

internal sealed class HidInfo
{
    internal int Vendor, Product, UsagePage, Usage, FeatureLength, InputLength, OutputLength;
    internal string Name;
    internal IntPtr Preparsed;

    internal static HidInfo From(IntPtr handle, bool keepPreparsed = false)
    {
        var attributes = new HidNative.HIDD_ATTRIBUTES();
        attributes.Size = Marshal.SizeOf(typeof(HidNative.HIDD_ATTRIBUTES));
        IntPtr data;
        if (!HidNative.HidD_GetAttributes(handle, ref attributes) || !HidNative.HidD_GetPreparsedData(handle, out data)) return null;
        var caps = new HidNative.HIDP_CAPS { Reserved = new ushort[17] };
        bool ok = HidNative.HidP_GetCaps(data, ref caps) == HidNative.HidpSuccess;
        if (!ok || !keepPreparsed) { HidNative.HidD_FreePreparsedData(data); data = IntPtr.Zero; }
        return !ok ? null : new HidInfo { Vendor = attributes.VendorID, Product = attributes.ProductID, Preparsed = data,
            UsagePage = caps.UsagePage, Usage = caps.Usage, OutputLength = caps.OutputReportByteLength,
            FeatureLength = caps.FeatureReportByteLength, InputLength = caps.InputReportByteLength, Name = HidNative.ProductName(handle) };
    }
}

// Devices that declare a standard battery field in their HID descriptor.
internal sealed class HidBatterySource : IBatterySource
{
    private const int Input = 0, Feature = 2, CapsSize = 72;
    private static readonly string[] Handled = { "vid_1532", "vid_3151", "vid_25a7&pid_fa7b", "vid_25a7&pid_fa7c",
        "vid_320f&pid_5055", "vid_0d8c&pid_033b", "{00001812", "{00001124" }; // own source or Bluetooth

    public string Prefix { get { return "hid-"; } }
    public int IntervalSeconds { get { return 60; } }

    internal struct Field { internal ushort Page, Usage, Link; internal byte Report; internal int Min, Max; }

    // HIDP_VALUE_CAPS: page 0, report id 2, link collection 6, is-range 12, logical range 40/44, usage 56.
    internal static List<Field> Fields(IntPtr preparsed, int type)
    {
        var result = new List<Field>();
        ushort count = 256;
        var raw = new byte[count * CapsSize];
        if (HidNative.HidP_GetValueCaps(type, raw, ref count, preparsed) != HidNative.HidpSuccess) return result;
        for (int at = 0; at < count * CapsSize; at += CapsSize)
            result.Add(new Field { Page = BitConverter.ToUInt16(raw, at), Report = raw[at + 2], Link = BitConverter.ToUInt16(raw, at + 6),
                Min = BitConverter.ToInt32(raw, at + 40), Max = BitConverter.ToInt32(raw, at + 44), Usage = BitConverter.ToUInt16(raw, at + 56) });
        return result;
    }

    internal static bool IsCharge(Field f)
    {
        // Generic Device / Battery Strength; Battery System / relative or absolute state of charge.
        return (f.Page == 0x06 && f.Usage == 0x20) || (f.Page == 0x85 && (f.Usage == 0x64 || f.Usage == 0x65));
    }

    public List<DeviceReading> Read(List<string> others)
    {
        var result = new List<DeviceReading>();
        var rest = new Dictionary<int, string>();
        foreach (string path in HidNative.HidPaths(null))
        {
            bool own = Handled.Any(h => path.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0);
            if (own && (others == null || path.IndexOf("vid_1532", StringComparison.OrdinalIgnoreCase) < 0)) continue;
            IntPtr handle = HidNative.Open(path, 0);
            if (handle == IntPtr.Zero) continue;
            HidInfo info = null;
            try
            {
                info = HidInfo.From(handle, true);
                if (info == null) continue;
                int id = info.Vendor << 16 | info.Product;
                if (info.Name != "") rest[id] = info.Name;
                if (own) continue;
                int? percent = Charge(handle, info);
                if (!percent.HasValue) continue;
                string key = Prefix + id.ToString("x8");
                if (result.Any(r => r.Key == key)) continue;
                string name = info.Name == "" ? "HID " + info.Vendor.ToString("X4") + ":" + info.Product.ToString("X4") : info.Name;
                result.Add(new DeviceReading { Key = key, Name = name, Source = "HID", Connected = true, Percent = percent,
                    Kind = BatterySources.GuessKind(name, 0) });
            }
            finally
            {
                if (info != null && info.Preparsed != IntPtr.Zero) HidNative.HidD_FreePreparsedData(info.Preparsed);
                HidNative.CloseHandle(handle);
            }
        }
        if (others != null) others.AddRange(rest.Values.Where(n => result.All(r => r.Name != n)));
        return result;
    }

    private static int? Charge(IntPtr handle, HidInfo info)
    {
        foreach (int type in new[] { Feature, Input })
        {
            int length = type == Feature ? info.FeatureLength : info.InputLength;
            if (length == 0) continue;
            foreach (Field f in Fields(info.Preparsed, type).Where(IsCharge))
            {
                var report = new byte[length];
                report[0] = f.Report;
                uint value;
                bool read = type == Feature ? HidNative.HidD_GetFeature(handle, report, length) : HidNative.HidD_GetInputReport(handle, report, length);
                if (!read || f.Max <= f.Min || HidNative.HidP_GetUsageValue(type, f.Page, f.Link, f.Usage, out value,
                    info.Preparsed, report, (uint)length) != HidNative.HidpSuccess || value > f.Max || value < f.Min) continue;
                return (int)Math.Round(100.0 * (value - f.Min) / (f.Max - f.Min));
            }
        }
        return null;
    }
}

// Laptop batteries and UPS units served by the Windows battery driver. The only source with real wear data.
internal sealed class SystemBatterySource : IBatterySource
{
    private const uint QueryTag = 0x294040, QueryInformation = 0x294044, QueryStatus = 0x29404C;

    public string Prefix { get { return "win-"; } }
    public int IntervalSeconds { get { return 30; } }

    public List<DeviceReading> Read(List<string> others)
    {
        var result = new List<DeviceReading>();
        var type = new HidNative.GUID { Data1 = 0x72631E54, Data2 = 0x78A4, Data3 = 0x11D0,
            Data4 = new byte[] { 0xBC, 0xF7, 0x00, 0xAA, 0x00, 0xB7, 0xB3, 0x2A } };
        foreach (string path in HidNative.Paths(type, null))
        {
            IntPtr handle = HidNative.Open(path, HidNative.GENERIC_READ | HidNative.GENERIC_WRITE);
            if (handle == IntPtr.Zero) continue;
            try
            {
                byte[] tag = Call(handle, QueryTag, new byte[4], 4);
                if (tag == null || BitConverter.ToUInt32(tag, 0) == 0) continue;
                byte[] info = Call(handle, QueryInformation, Join(tag, 8), 36);
                byte[] status = Call(handle, QueryStatus, Join(tag, 16), 16);
                if (info == null || status == null) continue;
                DeviceReading reading = Parse(info, status);
                if (reading == null) continue;
                reading.Key = Prefix + BatterySources.Hash(path);
                result.Add(reading);
            }
            finally { HidNative.CloseHandle(handle); }
        }
        return result;
    }

    // BATTERY_INFORMATION: capabilities 0, design 12, full 16, cycles 32. BATTERY_STATUS: state 0, capacity 4.
    internal static DeviceReading Parse(byte[] info, byte[] status)
    {
        uint capabilities = BitConverter.ToUInt32(info, 0), design = BitConverter.ToUInt32(info, 12);
        uint full = BitConverter.ToUInt32(info, 16), cycles = BitConverter.ToUInt32(info, 32);
        uint state = BitConverter.ToUInt32(status, 0), capacity = BitConverter.ToUInt32(status, 4);
        if (full == 0 || full == uint.MaxValue || capacity == uint.MaxValue) return null;
        bool ups = (capabilities & 0x20000000) != 0, relative = (capabilities & 0x40000000) != 0;
        return new DeviceReading {
            Name = ups ? "ИБП" : "Аккумулятор ноутбука", Source = "Windows", Connected = true,
            Kind = ups ? DeviceKind.Ups : DeviceKind.Laptop,
            Percent = (int)Math.Min(100, Math.Round(100.0 * capacity / full)), Charging = (state & 4) != 0,
            Health = relative || design == 0 || design == uint.MaxValue ? null : (int?)Math.Min(100, Math.Round(100.0 * full / design)),
            Cycles = cycles == 0 || cycles > 100000 ? null : (int?)cycles
        };
    }

    private static byte[] Join(byte[] tag, int zeros)
    {
        var data = new byte[4 + zeros];
        Array.Copy(tag, data, 4);
        return data;
    }

    private static byte[] Call(IntPtr handle, uint code, byte[] input, int outputLength)
    {
        var output = new byte[outputLength];
        int returned;
        return DeviceIoControl(handle, code, input, input.Length, output, outputLength, out returned, IntPtr.Zero)
            && returned >= outputLength ? output : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint code, byte[] input, int inputLength,
        byte[] output, int outputLength, out int returned, IntPtr overlapped);
}
