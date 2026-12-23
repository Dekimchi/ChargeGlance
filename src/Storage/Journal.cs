using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

internal static class Journal
{
    private static readonly BlockingCollection<Dictionary<string, object>> queue =
        new BlockingCollection<Dictionary<string, object>>(1024);
    private static readonly string session = Guid.NewGuid().ToString("N");
    private static readonly string version = typeof(Journal).Assembly.GetName().Version.ToString();
    private static readonly ConcurrentDictionary<string, DateTime> lastFailure = new ConcurrentDictionary<string, DateTime>();
    private static Thread writer;
    private static int dropped;
    private static string activePath;
    private static DateTime nextCleanup;
    internal static volatile bool WriteError;
    internal static string Folder { get { return Path.Combine(StateStore.Root, "logs"); } }
    internal const long FileLimit = 5 * 1024 * 1024;

    internal static void Start()
    {
        writer = new Thread(WriteLoop) { IsBackground = true, Name = "Battery journal" };
        writer.Start();
        Event("app_start", "mode", AppSettings.Logging.ToString(), "swap_threshold", AppSettings.SwapThreshold);
    }

    internal static void Stop()
    {
        Event("app_stop");
        queue.CompleteAdding();
        writer.Join(2000);
    }

    internal static void Failure(string operation, Exception ex)
    {
        DateTime now = DateTime.UtcNow, previous;
        if (lastFailure.TryGetValue(operation, out previous) && now - previous < TimeSpan.FromMinutes(1)) return;
        lastFailure[operation] = now;
        Event("operation_failed", "operation", operation, "exception", ex.GetType().Name, "code", ex.HResult);
    }

    // Values must be immutable primitives, never HID paths, input events or exception messages.
    internal static void Event(string name, params object[] fields)
    {
        if (StateStore.ReadOnly || AppSettings.Logging == LogMode.Off || queue.IsAddingCompleted) return;
        var row = new Dictionary<string, object> {
            {"schema", 1}, {"version", version}, {"session", session},
            {"ts_utc", DateTime.UtcNow.ToString("o")}, {"event", name}
        };
        for (int i = 0; i < fields.Length; i += 2) row[(string)fields[i]] = fields[i + 1];
        try
        {
            if (!queue.TryAdd(row)) Interlocked.Increment(ref dropped);
        }
        catch (InvalidOperationException) { /* shutdown */ }
    }

    private static void WriteLoop()
    {
        var json = new JavaScriptSerializer();
        DateTime retryAt = DateTime.MinValue;
        foreach (var row in queue.GetConsumingEnumerable())
        {
            if (DateTime.UtcNow < retryAt) { Interlocked.Increment(ref dropped); continue; }
            int missed = Interlocked.Exchange(ref dropped, 0);
            try
            {
                if (missed > 0) row["dropped"] = missed;
                string line = json.Serialize(row) + "\n";
                DateTime now = DateTime.UtcNow;
                Directory.CreateDirectory(Folder);
                string prefix = "events-" + now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
                if (activePath == null || !Path.GetFileName(activePath).StartsWith(prefix)
                    || (File.Exists(activePath) && new FileInfo(activePath).Length + System.Text.Encoding.UTF8.GetByteCount(line) > FileLimit))
                {
                    int part = 0;
                    do { activePath = Path.Combine(Folder, prefix + "-" + (part++).ToString("D3") + ".jsonl"); }
                    while (File.Exists(activePath) && new FileInfo(activePath).Length + System.Text.Encoding.UTF8.GetByteCount(line) > FileLimit);
                    nextCleanup = DateTime.MinValue;
                }
                File.AppendAllText(activePath, line);
                if (now >= nextCleanup)
                {
                    Cleanup(now, activePath);
                    nextCleanup = now.AddHours(1);
                }
                WriteError = false;
            }
            catch (Exception ex)
            {
                WriteError = true;
                Interlocked.Add(ref dropped, missed + 1);
                retryAt = DateTime.UtcNow.AddSeconds(30);
                Trace.WriteLine("Journal: " + ex.GetType().Name);
            }
        }
    }

    internal static void Cleanup(DateTime now, string active)
    {
        FileInfo[] files = new DirectoryInfo(Folder).GetFiles("events-*.jsonl");
        Array.Sort(files, (a,b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        long retained = FileLimit; // Reserve one full file for the current writer.
        foreach (FileInfo file in files)
        {
            if (file.FullName == active) continue;
            if (file.LastWriteTimeUtc < now.AddDays(-14) || retained + file.Length > FileLimit * 10)
                file.Delete();
            else retained += file.Length;
        }
    }
}
