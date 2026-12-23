using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

// Only the tray writes state. Tests redirect Root before accessing any settings.
internal static class StateStore
{
    internal static string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChargeGlance");
    internal static bool ReadOnly;

    internal static Dictionary<string, string> Load(string name)
    {
        var data = new Dictionary<string, string>();
        try
        {
            string path = Path.Combine(Root, name);
            if (File.Exists(path))
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) data[line.Substring(0, eq)] = line.Substring(eq + 1);
                }
            }
        }
        catch (Exception ex) { Journal.Failure("load:" + name, ex); }
        return data;
    }

    internal static int? Number(Dictionary<string, string> data, string key, int min, int max)
    {
        string s;
        int value;
        if (data.TryGetValue(key, out s) && int.TryParse(s, out value) && value >= min && value <= max)
            return value;
        return null;
    }

    internal static DateTime Timestamp(Dictionary<string, string> data, string key)
    {
        string s;
        long ticks;
        if (data.TryGetValue(key, out s) && long.TryParse(s, out ticks)
            && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
            return new DateTime(ticks, DateTimeKind.Utc);
        return DateTime.MinValue;
    }

    internal static bool Save(string name, params object[] pairs)
    {
        if (ReadOnly) return false;
        string path = Path.Combine(Root, name);
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Root);
            using (var writer = new StreamWriter(temp, false))
                for (int i = 0; i < pairs.Length; i += 2)
                    writer.WriteLine(pairs[i] + "=" + Convert.ToString(pairs[i + 1], CultureInfo.InvariantCulture));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            return true;
        }
        catch (Exception ex) { Journal.Failure("save:" + name, ex); return false; }
    }
}
