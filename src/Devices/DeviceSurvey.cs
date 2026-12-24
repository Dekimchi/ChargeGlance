using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// Description of connected devices, so support for a new one can be judged without this computer.
// The search inside it sends the usual charge requests to supported devices; unknown ones are only described.
internal static class DeviceSurvey
{
    private const int Input = 0, Output = 1, Feature = 2, CapsSize = 72, FieldLimit = 40;

    internal static string Text()
    {
        var text = new StringBuilder();
        Version version = typeof(DeviceSurvey).Assembly.GetName().Version;
        text.AppendLine("ChargeGlance " + version.ToString(3));
        text.AppendLine("Windows " + Environment.OSVersion.Version);
        text.AppendLine("Файл описывает устройства. Журнала, истории заряда и серийных номеров в нём нет.");
        text.AppendLine();

        Discovery found = new DeviceHub().Discover();
        // Search does not ask Lunacy: the request is experimental. The saved file still needs the outcome.
        if (found.Found.Any(r => r.Key.StartsWith("lunacy-"))) LunacySource.Probe();
        text.AppendLine("Найдены, прочерк значит, что заряд не получен:");
        if (found.Found.Count == 0) text.AppendLine("  нет");
        foreach (DeviceReading r in found.Found)
            text.AppendLine("  " + r.Name + "  " + r.Source + "  " + (r.Percent.HasValue ? (r.Approximate ? "≈" : "") + r.Percent + "%" : "-")
                + (r.Connected ? "" : "  не подключено"));
        text.AppendLine();
        text.AppendLine("Остальные, без данных о заряде:");
        if (found.Others.Count == 0) text.AppendLine("  нет");
        foreach (string name in found.Others) text.AppendLine("  " + name);
        text.AppendLine();

        List<string> answers = ProtocolTrace.Lines();
        if (answers.Count > 0)
        {
            text.AppendLine("Ответы на запрос заряда:");
            foreach (string line in answers) text.AppendLine("  " + line);
            text.AppendLine();
        }

        BluetoothSource.Describe(text);
        text.AppendLine();
        Hid(text);
        return text.ToString();
    }

    // Keeps the model of the device and drops the instance id, which can be a serial number.
    internal static string Interface(string path)
    {
        string text = path ?? "";
        Match usb = Regex.Match(text, @"vid_([0-9a-f]{4})&pid_([0-9a-f]{4})([^#]*)", RegexOptions.IgnoreCase);
        if (usb.Success)
            return "vid_" + usb.Groups[1].Value.ToLowerInvariant() + "&pid_" + usb.Groups[2].Value.ToLowerInvariant()
                + usb.Groups[3].Value.ToLowerInvariant();
        // Bluetooth paths carry the device address after the model; only the model is kept.
        Match radio = Regex.Match(text, @"vid&([0-9a-f]{4,8})_pid&([0-9a-f]{4})", RegexOptions.IgnoreCase);
        if (radio.Success)
            return "vid&" + radio.Groups[1].Value.ToLowerInvariant() + "_pid&" + radio.Groups[2].Value.ToLowerInvariant();
        return "hid";
    }

    private static void Hid(StringBuilder text)
    {
        text.AppendLine("HID:");
        List<string> paths = HidNative.HidPaths(null);
        if (paths.Count == 0) text.AppendLine("  устройств нет");
        foreach (string path in paths.OrderBy(Interface))
        {
            IntPtr handle = HidNative.Open(path, 0);
            if (handle == IntPtr.Zero)
            {
                text.AppendLine("  " + Interface(path) + "  не открылось");
                continue;
            }
            IntPtr preparsed = IntPtr.Zero;
            try
            {
                var attributes = new HidNative.HIDD_ATTRIBUTES();
                attributes.Size = Marshal.SizeOf(typeof(HidNative.HIDD_ATTRIBUTES));
                if (!HidNative.HidD_GetAttributes(handle, ref attributes) || !HidNative.HidD_GetPreparsedData(handle, out preparsed))
                {
                    text.AppendLine("  " + Interface(path) + "  описание недоступно");
                    continue;
                }
                var caps = new HidNative.HIDP_CAPS { Reserved = new ushort[17] };
                if (HidNative.HidP_GetCaps(preparsed, ref caps) != HidNative.HidpSuccess)
                {
                    text.AppendLine("  " + Interface(path) + "  описание недоступно");
                    continue;
                }
                string product = HidNative.ProductName(handle);
                string maker = Manufacturer(handle);
                text.AppendLine("  " + Interface(path));
                text.AppendLine("    имя: " + (product == "" ? "нет" : product) + (maker == "" ? "" : "  производитель: " + maker));
                text.AppendLine("    страница " + Hex(caps.UsagePage) + ", назначение " + Hex(caps.Usage)
                    + ", отчёты: вход " + caps.InputReportByteLength + ", выход " + caps.OutputReportByteLength
                    + ", feature " + caps.FeatureReportByteLength);
                Fields(text, preparsed, Input, "вход");
                Fields(text, preparsed, Output, "выход");
                Fields(text, preparsed, Feature, "feature");
            }
            finally
            {
                if (preparsed != IntPtr.Zero) HidNative.HidD_FreePreparsedData(preparsed);
                HidNative.CloseHandle(handle);
            }
        }
    }

    private static void Fields(StringBuilder text, IntPtr preparsed, int type, string kind)
    {
        ushort count = 256;
        var raw = new byte[count * CapsSize];
        if (HidNative.HidP_GetValueCaps(type, raw, ref count, preparsed) != HidNative.HidpSuccess || count == 0) return;
        int shown = Math.Min((int)count, FieldLimit);
        for (int i = 0; i < shown; i++)
        {
            int at = i * CapsSize;
            ushort page = BitConverter.ToUInt16(raw, at);
            byte report = raw[at + 2];
            int min = BitConverter.ToInt32(raw, at + 40), max = BitConverter.ToInt32(raw, at + 44);
            ushort usage = BitConverter.ToUInt16(raw, at + 56);
            bool charge = (page == 0x06 && usage == 0x20) || (page == 0x85 && (usage == 0x64 || usage == 0x65));
            text.AppendLine("    " + kind + " id " + report + "  страница " + Hex(page) + "  поле " + Hex(usage)
                + "  " + min + ".." + max + (charge ? "  поле заряда" : ""));
        }
        if (count > FieldLimit) text.AppendLine("    " + kind + ": ещё полей " + (count - FieldLimit));
    }

    private static string Manufacturer(IntPtr handle)
    {
        var text = new StringBuilder(127);
        return HidNative.HidD_GetManufacturerString(handle, text, 254) ? text.ToString().Trim() : "";
    }

    private static string Hex(ushort value) { return "0x" + value.ToString("X4"); }
}
