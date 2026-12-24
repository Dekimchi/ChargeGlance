using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using System.IO.Compression;
using System.Reflection;

internal static class BatteryTests
{
    private static readonly DateTime start = DateTime.UtcNow.AddHours(-4);
    private static int passed;

    private static void Check(bool ok, string test)
    {
        if (!ok) throw new Exception(test);
        Console.WriteLine("OK " + test);
        passed++;
    }

    private static BatteryStatus Sample(int sec, int? mouse, int? dock, int? hz)
    {
        return new BatteryStatus {
            DeviceFound = true, MouseOnline = mouse.HasValue, UpdatedAt = start.AddSeconds(sec),
            MousePercent = mouse, RawMouse = mouse, DockPercent = dock, RawDock = dock,
            PollingHz = hz, RawHz = hz, RateRequested = hz.HasValue,
            RateAt = hz.HasValue ? (DateTime?)start.AddSeconds(sec) : null, Attempts = 1
        };
    }

    private static void Cache()
    {
        var cache = new ConnectionCache();
        var reads = new List<int>();
        BatteryStatus s = null;
        for (int sec = 0; sec <= 65; sec += 5)
        {
            bool read = cache.RateDue(start.AddSeconds(sec));
            if (read) reads.Add(sec);
            s = Sample(sec, 60, 100, read ? (int?)(sec == 0 ? 1000 : 8000) : null);
            cache.Apply(s);
        }
        Check(reads.SequenceEqual(new[] {0,30,60}), "30 second HID cadence");
        Check(s.PollingHz == 8000 && s.RateAt == start.AddSeconds(60) && s.RateSource == "cache", "rate origin");
        s = Sample(90, 60, 100, null);
        s.RateRequested = true;
        cache.Apply(s);
        Check(cache.RateDue(start.AddSeconds(95)) && s.RateAt == start.AddSeconds(60), "failed request retries");
        s = Sample(95, null, 100, null);
        cache.Apply(s);
        Check(s.MouseFromCache && !s.FreshRate && !s.SwapReady && cache.RateDue(s.UpdatedAt), "disconnected");
        var restored = new ConnectionCache();
        Check(restored.RateDue(start.AddSeconds(100)), "startup ignores cached rate age");
        StateStore.ReadOnly = true;
        string path = Path.Combine(StateStore.Root, "mouse-cache.txt");
        string before = File.ReadAllText(path);
        new BatteryMonitor().Apply(Sample(120, 1, 10, 1000));
        Check(File.ReadAllText(path) == before && !File.Exists(Path.Combine(StateStore.Root, "dock-swap.txt")), "read-only CLI");
        StateStore.ReadOnly = false;
    }

    private static void Swap()
    {
        var c = new DockSwapCorrector();
        c.Apply(Sample(0, 20, 100, 1000));
        var s = Sample(5, 100, 100, 1000);
        c.Apply(s);
        Check(s.DockEstimated && s.DockPercent == 20 && s.RawDock == 100 && !s.LiveDock, "synthetic dock isolated");
        var notices = new NotificationState();
        Check(notices.Next(s, s.UpdatedAt) == null, "no warning for inferred charge");
        c = new DockSwapCorrector();
        s = Sample(10, null, null, null);
        s.DeviceFound = false;
        c.Apply(s);
        Check(s.DockPercent == null && !s.DockCharging, "no phantom dock");
        s = Sample(185, 99, 100, 1000);
        c.Apply(s);
        Check(s.DockUnconfirmed && !s.DockFull && notices.Next(s, s.UpdatedAt) == null, "timeout cannot signal full");
        s = Sample(190, 99, 21, 1000);
        c.Apply(s);
        Check(s.LiveDock && s.DockPercent == 21, "real value ends correction");
        c.Apply(Sample(195, 19, 100, 1000));
        c.Apply(Sample(200, 100, 100, 1000));
        s = Sample(205, 19, 100, 1000);
        c.Apply(s);
        Check(s.DockFull && !s.DockEstimated, "reinserted same battery");
        Check(notices.Next(s, s.UpdatedAt) == "low_mouse" && NotificationState.Text("low_mouse", s).Contains("можно менять"), "low charge says that the spare is ready");
        notices.Next(Sample(210, null, 100, null), start.AddSeconds(210));
        Check(notices.Next(s, s.UpdatedAt) == null, "no repeat on reconnect");
        notices.Next(Sample(215, 70, 99, 1000), start.AddSeconds(215));
        s = Sample(220, 70, 100, 1000);
        Check(notices.Next(s, s.UpdatedAt) == "dock_full" && notices.Next(s, s.UpdatedAt) == null, "one full notification");
        Check(notices.Next(Sample(230, 5, 100, 1000), start.AddSeconds(260)) == null, "no stale warning");
    }

    private static void Models()
    {
        var mouse = new RuntimeEstimator(false);
        var dock = new RuntimeEstimator(true);
        BatteryStatus s = null;
        for (int t = 0; t <= 1200; t += 5)
        {
            s = Sample(t, 80 - t / 600, 95 + t / 240, 1000);
            mouse.Observe(s);
            dock.Observe(s);
        }
        Check(s.MouseMinutes < 43 * 60 * 0.78 && s.DockFull && !s.DockMinutes.HasValue, "learned 1K and dock");
        int? learned = s.MouseMinutes;
        s = Sample(1205, 78, 100, 8000);
        mouse.Observe(s);
        Check(s.MouseMinutes == (int)Math.Round(17 * 60 * .78), "8K independent prior");
        s = Sample(1210, 78, 100, 1000);
        new RuntimeEstimator(false).Observe(s);
        Check(s.MouseMinutes == learned, "profile survives restart");
        mouse.Observe(Sample(2410, 76, 100, 8000));
        Check(!File.Exists(Path.Combine(StateStore.Root, "model-8000.txt")), "gap not learned");
        s = Sample(2415, 76, 50, 8000);
        s.DockEstimated = true;
        s.RateAt = start;
        mouse.Observe(s);
        dock.Observe(s);
        Check(!s.DockMinutes.HasValue && !s.MouseMinutes.HasValue, "unverified input not trained");
    }

    private static void IdentityAndAlerts()
    {
        var c = new DockSwapCorrector();
        var s = Sample(1800, 20, 100, 1000);
        c.Apply(s);
        string old = s.MouseCell;
        s = Sample(1805, 100, 100, 1000);
        c.Apply(s);
        Check(s.CellPending && s.MouseCell == old, "no cell flip on assumed swap");
        s = Sample(1810, 100, 20, 1000);
        c.Apply(s);
        Check(!s.CellPending && s.MouseCell != old, "paired measurements flip cells");
        c = new DockSwapCorrector();
        c.Apply(s = Sample(1815, 100, 20, 1000));
        Check(s.MouseCell != old, "identity persisted");
        c.SwitchCells(true);
        new DockSwapCorrector().Apply(s = Sample(1820, 99, 21, 1000));
        Check(s.MouseCell == old, "manual cell correction");

        var n = new NotificationState();
        s = Sample(0,60,5,1000);
        Check(n.Next(s,s.UpdatedAt) == null,"low spare in the dock is not an event");
        s = Sample(5,24,60,1000);
        Check(n.Next(s,s.UpdatedAt) == "low_mouse" && NotificationState.Text("low_mouse",s).Contains("ещё заряжается"),"low charge says that the spare is charging");
        s = Sample(10,23,60,1000);
        Check(n.Next(s,s.UpdatedAt) == null,"one low warning per level");
        s = Sample(15,10,60,1000);
        Check(n.Next(s,s.UpdatedAt) == "low_mouse","second warning at 10%");
        s = Sample(20,null,null,null);
        s.Error = "offline";
        Check(n.Next(s,s.UpdatedAt) == null,"sleep is not an event");
        foreach (string key in AppSettings.AlertKeys) AppSettings.SetAlert(key,key == "fast_drop" || key == "stalled");
        AppSettings.Load();
        n = new NotificationState();
        s = Sample(0,60,60,1000);
        n.Next(s,s.UpdatedAt);
        s = Sample(5,55,60,1000);
        Check(n.Next(s,s.UpdatedAt)=="fast_drop","rapid discharge");
        string type = null;
        for (int t=10;t<=1810;t+=10)
        {
            s = Sample(t,50,35,1000);
            type = n.Next(s,s.UpdatedAt) ?? type;
        }
        Check(type=="stalled","stalled dock");
        s = Sample(1900,19,100,1000);
        Check(n.Next(s,s.UpdatedAt)==null,"disabled alerts after reload");
        StateStore.Save("settings.txt","swapThreshold",25,"alerts",199);
        AppSettings.Load();
        Check(AppSettings.AlertKeys.All(AppSettings.Enabled),"1.x alert mask migrated");
        new RuntimeEstimator(false).Observe(s);
        Check(s.ThresholdMinutes==0 && s.MouseConfidence!=null,"threshold already reached");
        s = Sample(2205,78,100,1000);
        new RuntimeEstimator(false).Observe(s);
        Check(s.ThresholdMinutes > 0 && s.ThresholdMinutes < s.MouseMinutes,"forecast to swap threshold");
    }

    private static void Survey()
    {
        Check(DeviceSurvey.Interface(@"\\?\hid#vid_320F&pid_5055&mi_00#7&1a2b3c4d&0&0000#{guid}") == "vid_320f&pid_5055&mi_00", "survey drops the instance id");
        Check(DeviceSurvey.Interface(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002045e_pid&02fd&col01#8&deadbeef&0&0000#{guid}")
            == "vid&0002045e_pid&02fd", "survey hides a bluetooth address");
        string text = DeviceSurvey.Text();
        Check(text.StartsWith("ChargeGlance ") && text.Contains("HID:") && text.Contains("Bluetooth:")
            && text.IndexOf("serial", StringComparison.OrdinalIgnoreCase) < 0, "device survey is readable");
        Check(text.IndexOf("Lunacy Louder, только чтение:", StringComparison.Ordinal) < 0
            || text.Contains("слушали 2 с, без записи:"), "lunacy survey only reads");
    }

    private static void History()
    {
        string path = Path.Combine(StateStore.Root,"replay.jsonl");
        var json = new JavaScriptSerializer();
        DateTime origin = DateTime.UtcNow.AddMinutes(-51);
        using (var output = new StreamWriter(path))
        {
            for (int i=0; i<=50; i++)
                output.WriteLine(json.Serialize(new {
                    schema=1, ts_utc=origin.AddMinutes(i).ToString("o"), session="test", @event="battery_sample",
                    mouse_cell="A", mouse_source="hid", mouse_raw_pct=59-i/6,
                    dock_raw_pct=40+i, dock_source="hid", dock_display_pct=40+i, polling_hz=1000, rate_age_s=0
                }));
        }
        string model = Path.Combine(StateStore.Root,"model-1000.txt");
        string before = File.ReadAllText(model);
        var report = HistoryReport.Load(path);
        string replay = report.Replay();
        Check(report.Points.Count==51 && replay.Contains("1000 Гц") && replay.Contains("Док") &&
            replay.Contains("2 интервалов"), "replay independent windows");
        Check(replay==report.Replay() && File.ReadAllText(model)==before,"repeatable replay without writes");
        Check(report.CellReport("A").Contains("1000 Гц") && report.CellReport("B").Contains("Набор заряда"),"cell metrics");
        var export = Path.Combine(StateStore.Root,"report.zip");
        HistoryReport.Load().Export(export);
        using (var file=File.OpenRead(export))
        using (var zip=new ZipArchive(file,ZipArchiveMode.Read))
            Check(zip.GetEntry("events.jsonl").Length>0 && zip.GetEntry("report.txt").Length>0,"ZIP diagnostic export");

        // Appending reads only new complete lines.
        string log = Path.Combine(Journal.Folder,"events-99990101-000.jsonl");
        Func<int,int,bool,string> row = (minute,pct,on) => json.Serialize(new { schema=1, ts_utc=origin.AddMinutes(minute).ToString("o"),
            session="test", @event="device_sample", key="bt-test", pct=pct, connected=on }) + "\n";
        File.WriteAllText(log,row(0,90,true) + row(5,80,true));
        report = HistoryReport.Load();
        File.AppendAllText(log,row(10,80,false) + row(15,70,true) + row(16,60,true).Substring(0,20));
        report.Append(report.ReadNew());
        var list = report.Devices["bt-test"];
        Check(list.Count == 3 && list[0].Break && !list[1].Break && list[2].Break,"incremental history and gaps");
        report.Append(report.ReadNew());
        Check(list.Count == 3,"unfinished line waits");
        File.Delete(log);
    }

    private sealed class FakeSource : IBatterySource
    {
        internal List<DeviceReading> Next = new List<DeviceReading>();
        internal int Reads;
        internal string Quiet;
        public string Prefix { get { return "bt-"; } }
        public int IntervalSeconds { get { return 15; } }
        public List<DeviceReading> Read(List<string> others)
        {
            Reads++;
            if (others != null) others.Add("Проводная клавиатура");
            if (others != null && Quiet != null) others.Add(Quiet);
            return Next;
        }
    }

    private static DeviceReading Reading(string key, string name, DeviceKind kind, int? pct, bool on, bool? charging)
    {
        return new DeviceReading { Key=key, Name=name, Kind=kind, Percent=pct, Connected=on, Charging=charging, Source="Bluetooth" };
    }

    private static void Devices()
    {
        var source = new FakeSource();
        var hub = new DeviceHub(new IBatterySource[]{source});
        DateTime t = DateTime.UtcNow;
        hub.Poll(t,true);
        Check(source.Reads == 0,"unused sources are not polled");
        source.Next.Add(Reading("bt-1","Наушники",DeviceKind.Headset,40,true,null));
        hub.Add(source.Next[0]);
        hub.Edit("bt-1",d => { d.Name = "Мои = наушники\n"; d.Threshold = 30; });
        Func<int,int?,bool,List<Notice>> poll = (minute,pct,on) =>
        {
            source.Next[0] = Reading("bt-1","Наушники",DeviceKind.Headset,pct,on,null);
            return hub.Poll(t.AddMinutes(minute),true);
        };
        for (int m=0; m<10; m++) poll(m,40,true);
        Check(poll(10,30,true).Single().Text.StartsWith("Осталось 30%"),"device threshold");
        Check(Enumerable.Range(11,59).Sum(m => poll(m,30,true).Count) == 0,"one device warning per level");
        Check(poll(70,20,true).Count == 0,"no repeat inside the level");
        var device = hub.Snapshot().Single();
        Check(Math.Abs(device.Drain.PerHour.Value - 10) < .01 && device.MinutesLeft == 120,"rate from edges of 10% steps");
        poll(71,20,false);
        device = hub.Snapshot().Single();
        Check(!device.Connected && device.Percent == 20 && !device.MinutesLeft.HasValue,"disconnected keeps last value");
        Check(poll(200,100,true).Count == 0,"charged elsewhere is not announced");
        poll(201,95,true);
        Check(poll(202,100,true).Single().Type == "full","charged while connected");
        hub.Close();
        device = new DeviceHub(new IBatterySource[]{source}).Snapshot().Single();
        Check(device.Name == "Мои = наушники" && device.Threshold == 30 && device.Drain.Points > 0,"device restored");
        Check(UsageStats.For("bt-1").Sum(x => x.Drop) == 25,"monthly totals");
        int reads = source.Reads;
        hub.Poll(t.AddMinutes(202).AddSeconds(5),false);
        Check(source.Reads == reads,"source interval");
        hub.Edit("bt-1",d => d.AlertLow = false);
        Check(poll(203,5,true).Count == 0,"disabled device alert");
        hub.Remove("bt-1");
        Check(new DeviceHub(new IBatterySource[]{source}).Snapshot().Count == 0,"device removed");
        Check(hub.Discover().Others.Single() == "Проводная клавиатура","devices without charge listed");
        source.Next.Add(Reading("bt-pad","Xbox Wireless Controller",DeviceKind.Gamepad,100,true,null));
        source.Quiet = "Xbox Wireless Controller (Bluetooth)";
        Check(hub.Discover().Others.Contains("Xbox Wireless Controller (Bluetooth)"),"same name does not hide the second pad");
        source.Next.Clear();
        source.Quiet = null;
        Check(XboxBattery.Percent(2,1) == 20 && XboxBattery.Percent(0,1) == null && XboxBattery.Match(1,new List<int>{20}) == 20
            && XboxBattery.Match(2,new List<int>{20,55}) == null && XboxBattery.Note(20) == "уровень Xbox: низкий","xbox coarse battery level");

        var razer = RazerSource.Request(0x1F,0x80);
        Check(razer.Length == 91 && razer[89] == (0x02 ^ 0x07 ^ 0x80),"Razer request checksum");
        Protocols();
        Channel();
        var info = new byte[36];
        BitConverter.GetBytes(0x80000000u).CopyTo(info,0);
        BitConverter.GetBytes(50000).CopyTo(info,12);
        BitConverter.GetBytes(40000).CopyTo(info,16);
        BitConverter.GetBytes(321).CopyTo(info,32);
        var power = new byte[16];
        BitConverter.GetBytes(5).CopyTo(power,0);
        BitConverter.GetBytes(10000).CopyTo(power,4);
        var laptop = SystemBatterySource.Parse(info,power);
        Check(laptop.Percent == 25 && laptop.Health == 80 && laptop.Cycles == 321 && laptop.Charging == true,"laptop battery wear");
        Check(HidBatterySource.IsCharge(new HidBatterySource.Field { Page=6, Usage=0x20 }) &&
            !HidBatterySource.IsCharge(new HidBatterySource.Field { Page=1, Usage=0x30 }),"HID battery field");
    }

    private static byte[] Bytes(string hex, int length)
    {
        byte[] data = hex.Split(' ').Select(x => Convert.ToByte(x,16)).ToArray();
        Array.Resize(ref data,length);
        return data;
    }

    // A named pipe stands in for the device: requests and replies pass through the same overlapped calls.
    private static void Channel()
    {
        string name = "chargeglance-test-" + Guid.NewGuid().ToString("N");
        byte[] request = EvisionSource.Request(), answer = Bytes("04 20 00 1A 06 00 00 00 64 02",64), received = new byte[64];
        using (var device = new System.IO.Pipes.NamedPipeServerStream(name,System.IO.Pipes.PipeDirection.InOut,1,
            System.IO.Pipes.PipeTransmissionMode.Message,System.IO.Pipes.PipeOptions.Asynchronous))
        {
            var port = new HidPort { Path = @"\\.\pipe\" + name, Info = new HidInfo { InputLength = 64 } };
            var work = System.Threading.Tasks.Task.Run(() =>
            {
                device.WaitForConnection();
                device.Read(received,0,64); // the first request stays without an answer
                device.Read(received,0,64);
                device.Write(request,0,64); // echo
                device.Write(answer,0,64);
            });
            using (HidChannel channel = HidChannel.Open(port,true))
            {
                byte[] reply = channel.Ask(() => channel.Write(request),r => EvisionSource.IsReply(r,request),2,400);
                Check(reply != null && reply.SequenceEqual(answer) && received.SequenceEqual(request),"HID channel repeats the request and skips the echo");
                Check(channel.Wrote && channel.LastReport != null && channel.LastReport.SequenceEqual(answer),"HID channel keeps the accepted frame");
                Check(channel.Read(50) == null && channel.Error == 0
                    && ProtocolTrace.Outcome(true,0,channel,null) == "кадр не принят: " + ProtocolTrace.Hex(answer),"HID channel timeout");
            }
            work.Wait(2000);
        }
    }

    // Replies marked "live" were captured from real devices by the projects listed in README.
    private static void Protocols()
    {
        byte[] live40 = Bytes("09 04 00 00 00 02 28 00 00 00 00 00 00 00 00 00 1E",17);
        byte[] live75 = Bytes("09 04 00 00 00 02 4B 00 00 00 00 00 00 00 00 00 FB",17);
        byte[] ack = Bytes("09 00 01 00 00 00 00 00 00 00 00 00 00 00 00 00 4B",17);
        Check(CompxSource.Request(CompxSource.Battery).SequenceEqual(Bytes("08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49",17)),"Compx request");
        Check(CompxSource.IsReply(live40,4) && CompxSource.IsReply(live75,4) && !CompxSource.IsReply(ack,4),"Compx live replies");
        live75[6] = 0x4A;
        Check(!CompxSource.IsReply(live75,4),"Compx damaged reply");
        Func<bool,byte,byte,byte,DeviceReading> mouse = (cable,link,level,charging) =>
        {
            var r = new DeviceReading();
            CompxSource.Fill(r,cable,code => code == CompxSource.Link ? new byte[] { 9,3,0,0,0,1,link,0 } : new byte[] { 9,4,0,0,0,2,level,charging });
            return r;
        };
        Check(mouse(false,1,40,0).Percent == 40 && mouse(false,1,40,0).Charging == false && mouse(false,1,95,1).Charging == true,"Compx charge");
        Check(!mouse(false,0,40,0).Connected && mouse(true,0,40,1).Connected,"Compx stale charge of a switched off mouse");
        Check(!mouse(false,1,0,0).Connected && !mouse(false,1,255,0).Connected,"Compx impossible charge");
        Check(HidPort.Parent(@"\\?\hid#vid_25a7&pid_fa7c&mi_01&col05#8&1a2b&0&0004#{g}") == HidPort.Parent(@"\\?\HID#VID_25A7&PID_FA7C&MI_01&Col07#8&1a2b&0&0006#{g}")
            && HidPort.Parent(@"\\?\hid#vid_25a7&pid_fa7c&mi_01&col05#8&1a2b&0&0004#{g}") != HidPort.Parent(@"\\?\hid#vid_25a7&pid_fa7c&mi_01&col07#8&9f9f&0&0006#{g}"),"channels of one receiver");

        byte[] request = EvisionSource.Request();
        Check(request[1] == request.Skip(3).Sum(b => b) && EvisionSource.IsReply(Bytes("04 20 00 1A 06 00 00 00 64 02",64),request),"Evision live reply");
        Check(!EvisionSource.IsReply(request,request) && !EvisionSource.IsReply(Bytes("04 20 00 1A 06 00 00 FF 64 00",64),request),"Evision echo and error");

        request = LunacySource.Request();
        byte[] command = LunacySource.Command();
        Func<string,DeviceReading> headset = hex => { var r = new DeviceReading(); LunacySource.Fill(r,Bytes(hex,64)); return r; };
        Check(request[0] == 0x55 && command[0] == 0x41 && command[1] == 0x65 && command[2] == 0x01,"headset requests");
        Check(headset("55 65 50 02").Percent == 80 && headset("55 65 50 02").Charging == false && headset("55 65 50 03").Charging == true,"headset live replies");
        Check(LunacySource.IsReply(Bytes("41 65 50 02",64),command) && headset("41 65 50 02").Percent == 80,"headset reply on the command channel");
        Check(!LunacySource.IsReply(request,request) && !LunacySource.IsReply(command,command) && !headset("55 65 50 1A").Connected && !headset("55 65 00 00").Connected,"headset echo and sleep");
        Check(ProtocolTrace.Outcome(false,5,null,null) == "канал не открылся, ошибка 5","trace reports a channel that did not open");
        Check(ProtocolTrace.Outcome(true,0,null,Bytes("55 65 50 02",4)) == "55 65 50 02","trace keeps an accepted reply");
    }

    private static void Pump(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var stop = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        stop.Tick += delegate { stop.Stop(); frame.Continue = false; };
        stop.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static void Shot(System.Windows.Window window, string name, bool preview, bool page = false)
    {
        Pump(250);
        var root = (System.Windows.FrameworkElement)window.Content;
        if (page) root = (System.Windows.FrameworkElement)((System.Windows.Controls.Grid)root).Children.OfType<System.Windows.Controls.ScrollViewer>().Single().Content;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),(int)Math.Ceiling(root.ActualHeight),96,96,
            System.Windows.Media.PixelFormats.Pbgra32);
        var back = new System.Windows.Media.DrawingVisual();
        using (var dc = back.RenderOpen()) dc.DrawRectangle(window.Background,null,new System.Windows.Rect(root.RenderSize));
        bitmap.Render(back);
        bitmap.Render(root);
        Check(bitmap.PixelWidth > 200 && bitmap.PixelHeight > 60,"renders " + name);
        if (!preview) return;
        string path = Path.Combine(Path.GetTempPath(),"battery-" + name + ".png");
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var file = File.Create(path)) encoder.Save(file);
        Console.WriteLine(path);
    }

    private static void TraySheet()
    {
        int[] values = { 100, 87, 42, 25, 9 };
        using (var sheet = new Bitmap(620,130))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(28,32,36));
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            for (int i=0; i<6; i++)
                using (var icon = TrayIcon.Create(i < 5 ? (int?)values[i] : 64,i < 5,25))
                using (var small = new Icon(icon,16,16).ToBitmap())
                using (var large = new Icon(icon,32,32).ToBitmap())
                {
                    g.DrawImage(small,8+i*102,8,16,16);
                    g.DrawImage(large,30+i*102,8,32,32);
                    g.DrawImage(small,8+i*102,46,80,80);
                }
            sheet.Save(Path.Combine(Path.GetTempPath(),"battery-tray.png"),System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    // Works in a temporary folder under its own registry name; the real installation is not touched.
    private static void Installation(bool preview)
    {
        string folder = Path.Combine(StateStore.Root,"install");
        string name = "AMBatteryTest-" + Guid.NewGuid().ToString("N");
        var installer = new Installer { Folder = folder, RegistryName = name, Shortcut = Path.Combine(StateStore.Root,"menu","Заряд.lnk") };
        string uninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + name;
        Func<bool> registered = () => { using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(uninstallKey)) return key != null; };
        Func<byte,Dictionary<string,byte[]>> files = b => new Dictionary<string,byte[]> { { Installer.MainExe,new[]{b} }, { Installer.UninstallExe,new[]{b} } };
        try
        {
            foreach (bool remove in new[] { false, true })
            {
                var window = new SetupWindow(installer,remove) { WindowStartupLocation=System.Windows.WindowStartupLocation.Manual, Left=-4000, ShowActivated=false, ShowInTaskbar=false };
                window.Show();
                Shot(window,remove ? "setup-remove" : "setup",preview);
                window.Close();
            }
            installer.Install(files(1),true);
            Check(installer.Installed && installer.AutoStart && registered() && File.Exists(installer.Shortcut),"clean installation");
            File.WriteAllText(Path.Combine(folder,"settings.txt"),"swapThreshold=30");
            File.WriteAllText(Path.Combine(folder,"foreign.doc"),"");
            installer.Install(files(2),false);
            Check(File.ReadAllBytes(installer.MainPath)[0] == 2 && !installer.AutoStart && File.Exists(Path.Combine(folder,"settings.txt"))
                && Directory.GetFiles(folder,"*.new").Length == 0,"update keeps settings");
            installer.Uninstall(false);
            Check(!installer.Installed && !registered() && !File.Exists(installer.Shortcut) && File.Exists(Path.Combine(folder,"settings.txt")),"removal keeps data by default");
            installer.Install(files(3),true);
            installer.Uninstall(true);
            // A deleted file stays listed while another process, such as an antivirus, still has it open.
            for (int i = 0; i < 40 && Directory.GetFiles(folder).Length > 1; i++) System.Threading.Thread.Sleep(50);
            string left = string.Join(", ",Directory.GetFiles(folder).Select(Path.GetFileName));
            Check(left == "foreign.doc" && !installer.AutoStart,"full removal leaves foreign files" + (left == "foreign.doc" ? "" : ": " + left));

            string before = Path.Combine(StateStore.Root,"before");
            Directory.CreateDirectory(Path.Combine(before,"logs"));
            foreach (string file in new[] { "AMInfinityBattery.exe","AMInfinityBatteryCli.exe","settings.txt","device-am.txt","notes.txt",@"logs\events-1.jsonl" })
                File.WriteAllText(Path.Combine(before,file),"old");
            installer.Previous = Installer.Old(before,name + "-old",Path.Combine(StateStore.Root,"menu","old.lnk"));
            installer.Previous.AutoStart = true;
            Check(installer.Renaming && installer.AutoStartByDefault,"old name found");
            installer.Install(files(4),installer.AutoStartByDefault);
            Check(installer.AutoStart && !installer.Previous.AutoStart && !installer.Previous.Installed && !installer.Renaming,"old name replaced");
            Check(new[] { "settings.txt","device-am.txt",@"logs\events-1.jsonl" }.All(f => File.ReadAllText(Path.Combine(folder,f)) == "old" && File.Exists(Path.Combine(before,f)))
                && !File.Exists(Path.Combine(folder,"notes.txt")),"data moves to the new name");
        }
        finally { installer.Uninstall(true); if (installer.Previous != null) installer.Previous.Uninstall(true); }
    }

    private static AppCommands NoCommands()
    {
        return new AppCommands { SetRate=delegate{}, SetThreshold=delegate{}, SetAutoStart=delegate{}, AutoStart=() => true,
            Refresh=delegate{}, Open=delegate{}, SwitchCells=delegate{}, Changed=delegate{} };
    }

    private static void Windows(bool preview)
    {
        var source = new FakeSource();
        var hub = new DeviceHub(new IBatterySource[]{source});
        source.Next.Add(Reading("bt-xm5","WH-1000XM5",DeviceKind.Headset,70,true,null));
        source.Next.Add(Reading("bt-pad","Xbox Wireless Controller",DeviceKind.Gamepad,18,true,null));
        source.Next.Add(Reading("bt-viper","Razer Viper Ultimate",DeviceKind.Mouse,83,true,true));
        source.Next.Add(Reading("bt-phone","iPhone",DeviceKind.Phone,61,false,null));
        source.Next.Add(new DeviceReading { Key="bt-mouse", Name="Беспроводная мышь", Source="Приёмник 2,4 ГГц", Kind=DeviceKind.Mouse });
        source.Next.Add(new DeviceReading { Key="bt-lunacy", Name="Lunacy Louder", Source="Приёмник 2,4 ГГц", Kind=DeviceKind.Headset, Note=LunacySource.Warning });
        hub.Add(new DeviceReading { Key="am", Name="AM Infinity 8K", Source="Angry Miao", Kind=DeviceKind.Mouse });
        for (int i=0; i<3; i++) hub.Add(source.Next[i]);
        hub.Edit("bt-xm5",d => { d.Drain.Points=60; d.Drain.Seconds=60*1000; });
        hub.Edit("bt-viper",d => { d.Charge.Points=40; d.Charge.Seconds=40*70; });
        UsageStats.Add("bt-xm5",240,240*1000,0,0);
        UsageStats.Add("am-A@1000",310,310*1500,0,0);
        UsageStats.Add("am-B@8000",120,120*600,0,0);
        var am = Sample(2250,24,86,1000);
        am.MouseCell="A";
        new RuntimeEstimator(false).Observe(am);
        new RuntimeEstimator(true).Observe(am);
        var state = new AppState { Am=am, Devices=hub.Snapshot() };
        var history = HistoryReport.Load(Path.Combine(StateStore.Root,"replay.jsonl"));
        history.Devices["bt-xm5"] = Enumerable.Range(0,90).Select(i => new DevicePoint { At=DateTime.UtcNow.AddMinutes(-15*(90-i)),
            Percent=100-(i%45)/5*10, Break=i%45==0 }).ToList();
        var window = new MainWindow(hub,NoCommands()) { WindowStartupLocation=System.Windows.WindowStartupLocation.Manual, Left=-4000, Top=0,
            ShowActivated=false, ShowInTaskbar=false };
        window.Update(state);
        window.Show();
        Pump(600);
        window.Display(history);
        Shot(window,"devices",preview);
        window.ShowDevice("am");
        window.Height = 1700;
        Shot(window,"am",preview,true);
        window.ShowDevice("bt-xm5");
        window.Height = 1250;
        Shot(window,"device",preview);
        window.Height = 720;
        window.Height = 1100;
        window.ShowAdd();
        Shot(window,"add",preview);
        window.Height = 720;
        window.ShowSettings();
        Shot(window,"settings",preview);
        window.ShowDiagnostics();
        Shot(window,"diagnostics",preview);
        window.ShowAbout();
        Shot(window,"about",preview);
        window.Width = 780;
        window.ShowDevices();
        window.Update(new AppState());
        Shot(window,"empty",preview);
        window.Close();

        var flyout = new FlyoutWindow(NoCommands());
        flyout.Update(state);
        flyout.Left = -4000;
        flyout.Show();
        Shot(flyout,"flyout",preview);
        double height = flyout.ActualHeight;
        hub.Remove("bt-pad");
        flyout.Update(new AppState { Am=am, Devices=hub.Snapshot() });
        Pump(50);
        Check(height - flyout.ActualHeight == 54,"one line per device, two batteries included");
        flyout.Close();
        foreach (string key in hub.Snapshot().Select(d => d.Key)) hub.Remove(key);
    }
    private static void RaiseEvent(object control, string name, EventArgs args)
    {
        control.GetType().GetMethod("On"+name,BindingFlags.NonPublic|BindingFlags.Instance)
            .Invoke(control,new object[]{args});
    }

    // Exercise the real tray event wiring without registering an icon or polling HID.
    private static void TrayActions()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using (var app = new TrayApp())
        {
            var icon = (NotifyIcon)typeof(TrayApp).GetField("tray",fields).GetValue(app);
            var flyout = (FlyoutWindow)typeof(TrayApp).GetField("flyout",fields).GetValue(app);
            Func<MainWindow> window = () => (MainWindow)typeof(TrayApp).GetField("window",fields).GetValue(app);
            var left = new MouseEventArgs(MouseButtons.Left,1,0,0,0);
            var right = new MouseEventArgs(MouseButtons.Right,1,0,0,0);
            RaiseEvent(icon,"MouseClick",left);
            Check(window() != null && !flyout.IsVisible,"click opens the window");
            MainWindow first = window();
            first.WindowState = System.Windows.WindowState.Minimized;
            icon.ContextMenu.MenuItems.Cast<MenuItem>().Single(i=>i.DefaultItem).PerformClick();
            Check(window() == first && first.WindowState == System.Windows.WindowState.Normal,"menu restores the same window");
            first.Close();
            Check(window() == null,"closed window is released");
            string saved = AppSettings.Window;
            Check(saved.Split((char)59).Length == 5,"window position remembered");
            RaiseEvent(icon.ContextMenu,"Popup",EventArgs.Empty);
            RaiseEvent(icon,"MouseMove",right);
            RaiseEvent(icon,"MouseClick",left);
            Check(window() == null && !flyout.IsVisible,"hover and click blocked while native menu is active");
            RaiseEvent(icon,"MouseUp",right);
            RaiseEvent(icon,"MouseClick",left);
            Check(window() != null,"left click restored after closing menu");
        }
    }
    private static void Logs()
    {
        var monitor = new BatteryMonitor();
        for (int t = 0; t <= 60; t += 5)
            monitor.Apply(Sample(3000 + t, 40, 100, t % 30 == 0 ? (int?)1000 : null));
        monitor.Close();
        AppSettings.Logging = LogMode.Off;
        Journal.Event("forbidden");
        AppSettings.Logging = LogMode.Analytics;
        Journal.Stop();
        string path = Directory.GetFiles(Journal.Folder, "events-*.jsonl").First();
        var parser = new JavaScriptSerializer();
        var events = Directory.GetFiles(Journal.Folder, "events-*.jsonl").SelectMany(File.ReadAllLines)
            .Select(l => (string)parser.Deserialize<Dictionary<string, object>>(l)["event"]).ToList();
        Check(events.Count(x => x == "battery_sample") == 2 && events.Contains("poll_summary"), "minute sampling");
        Check(!events.Contains("forbidden") && !Journal.WriteError, "logging off");
        File.AppendAllText(path, "{");
        var output = new StringWriter();
        Check(HistoryReport.Print(output) == 0 && output.ToString().Contains("1000 Гц")
            && output.ToString().Contains("P90") && output.ToString().Contains("Пропущено строк: 1"), "report tolerates partial JSONL");
        string old = Path.Combine(Journal.Folder, "events-20000101-000.jsonl");
        File.WriteAllText(old, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-15));
        Journal.Cleanup(DateTime.UtcNow, path);
        Check(!File.Exists(old) && File.Exists(path), "retention");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string temp = Path.Combine(Path.GetTempPath(), "AMBattery-" + Guid.NewGuid().ToString("N"));
        StateStore.Root = temp;
        Directory.CreateDirectory(temp);
        try
        {
            Application.EnableVisualStyles();
            StateStore.Save("settings.txt", "swapThreshold", 200, "logging", "invalid");
            AppSettings.Load();
            Check(AppSettings.SwapThreshold == 25 && AppSettings.Logging == LogMode.Analytics, "invalid settings");
            Journal.Start();
            Cache();
            Swap();
            Models();
            IdentityAndAlerts();
            Logs();
            History();
            Survey();
            Devices();
            Windows(args.Contains("preview"));
            TrayActions();
            Installation(args.Contains("preview"));
            if (args.Contains("preview")) TraySheet();
            Console.WriteLine("Passed: " + passed);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(temp, true); }
    }
}
