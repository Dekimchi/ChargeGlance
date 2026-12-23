using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

// Per-user installation: no administrator rights, everything lives in the user profile.
internal sealed class Installer
{
    internal const string MainExe = "ChargeGlance.exe", CliExe = "ChargeGlanceCli.exe", UninstallExe = "Uninstall.exe";
    private static readonly string[] Data = { "settings.txt", "usage.txt", "device-*.txt", "model-*.txt", "dock-*.txt", "mouse-cache.txt", "runtime.txt" };
    private string mainExe = MainExe, cliExe = CliExe, exitSignal = Signals.Exit;
    internal string Folder = StateStore.Root;
    internal string RegistryName = "ChargeGlance";
    internal string Shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ChargeGlance.lnk");
    internal Installer Previous;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

    internal string MainPath { get { return Path.Combine(Folder, mainExe); } }
    internal bool Installed { get { return File.Exists(MainPath); } }

    // Before 2.3 the program was called AMInfinityBattery.
    internal static Installer Old(string folder, string registryName, string shortcut)
    {
        return new Installer { Folder = folder, RegistryName = registryName, Shortcut = shortcut,
            mainExe = "AMInfinityBattery.exe", cliExe = "AMInfinityBatteryCli.exe", exitSignal = "Local\\AMInfinityBatteryExit" };
    }

    internal static Installer Current()
    {
        return new Installer { Previous = Old(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AMInfinityBattery"), "AMInfinityBattery",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Заряд устройств.lnk")) };
    }

    internal bool Renaming { get { return !Installed && Previous != null && Previous.Installed; } }
    internal bool Update { get { return Installed || Renaming; } }
    internal bool AutoStartByDefault { get { return Renaming ? Previous.AutoStart : !Installed || AutoStart; } }

    // Data is copied, not moved: the old folder stays as a backup.
    private void CopyData()
    {
        foreach (string mask in Data)
            foreach (string file in Directory.GetFiles(Previous.Folder, mask)) File.Copy(file, Path.Combine(Folder, Path.GetFileName(file)), true);
        string logs = Path.Combine(Previous.Folder, "logs");
        if (!Directory.Exists(logs)) return;
        Directory.CreateDirectory(Path.Combine(Folder, "logs"));
        foreach (string file in Directory.GetFiles(logs, "events-*.jsonl")) File.Copy(file, Path.Combine(Folder, "logs", Path.GetFileName(file)), true);
    }

    internal bool AutoStart
    {
        get
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(RegistryName) != null;
        }
        set
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) key.SetValue(RegistryName, "\"" + MainPath + "\"");
                else key.DeleteValue(RegistryName, false);
        }
    }

    internal static Version Version { get { return typeof(Installer).Assembly.GetName().Version; } }

    internal void Install(Dictionary<string, byte[]> files, bool autoStart)
    {
        Directory.CreateDirectory(Folder);
        Stop();
        if (Renaming)
        {
            Previous.Stop();
            // Data left here by an earlier installation is newer than the old one.
            if (!File.Exists(Path.Combine(Folder, "settings.txt"))) CopyData();
        }
        // Write everything first, so a full disk cannot leave a mix of old and new files.
        foreach (var file in files) File.WriteAllBytes(Path.Combine(Folder, file.Key + ".new"), file.Value);
        foreach (string name in files.Keys)
        {
            string target = Path.Combine(Folder, name);
            if (File.Exists(target)) File.Replace(target + ".new", target, null);
            else File.Move(target + ".new", target);
        }
        AutoStart = autoStart;
        ShellLink.Create(Shortcut, MainPath, "Заряд беспроводных устройств");
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey + RegistryName))
        {
            string uninstall = "\"" + Path.Combine(Folder, UninstallExe) + "\" /uninstall";
            key.SetValue("DisplayName", "ChargeGlance");
            key.SetValue("DisplayVersion", Version.ToString(3));
            key.SetValue("Publisher", "Dekim");
            key.SetValue("DisplayIcon", MainPath);
            key.SetValue("InstallLocation", Folder);
            key.SetValue("UninstallString", uninstall);
            key.SetValue("EstimatedSize", (int)(files.Values.Sum(f => (long)f.Length) / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        if (Previous != null && Previous.Installed) Previous.Uninstall(false);
    }

    // Only files that belong to the program are deleted: the folder may hold something else.
    internal void Uninstall(bool deleteData)
    {
        Stop();
        AutoStart = false;
        File.Delete(Shortcut);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey + RegistryName, false);
        if (!Directory.Exists(Folder)) return;
        foreach (string name in new[] { mainExe, cliExe, UninstallExe, "am.png" }) File.Delete(Path.Combine(Folder, name));
        if (deleteData)
        {
            foreach (string mask in Data)
                foreach (string file in Directory.GetFiles(Folder, mask)) File.Delete(file);
            foreach (string backup in Directory.GetDirectories(Folder, "backup-*")) Directory.Delete(backup, true);
            string logs = Path.Combine(Folder, "logs");
            if (Directory.Exists(logs))
            {
                foreach (string file in Directory.GetFiles(logs, "events-*.jsonl")) File.Delete(file);
                if (!Directory.EnumerateFileSystemEntries(logs).Any()) Directory.Delete(logs);
            }
        }
        if (!Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder);
    }

    private List<Process> Running()
    {
        return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(mainExe)).Where(p =>
        {
            try { return string.Equals(p.MainModule.FileName, MainPath, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; } // another user's process or one that has just exited
        }).ToList();
    }

    private void Stop()
    {
        List<Process> running = Running();
        if (running.Count == 0) return;
        // Since 2.2 the program closes on request and saves its state.
        EventWaitHandle exit;
        if (EventWaitHandle.TryOpenExisting(exitSignal, out exit)) using (exit) exit.Set();
        else foreach (Process p in running) p.Kill();
        foreach (Process p in running)
            if (!p.WaitForExit(10000)) { p.Kill(); p.WaitForExit(5000); }
    }

    internal void Launch()
    {
        Process.Start(new ProcessStartInfo(MainPath) { WorkingDirectory = Folder, UseShellExecute = false });
    }

    internal static Dictionary<string, byte[]> Payload()
    {
        Assembly self = Assembly.GetExecutingAssembly();
        var files = new Dictionary<string, byte[]>();
        foreach (string name in new[] { MainExe, CliExe })
            using (Stream input = self.GetManifestResourceStream("payload." + name))
            using (var memory = new MemoryStream())
            {
                input.CopyTo(memory);
                files[name] = memory.ToArray();
            }
        files[UninstallExe] = File.ReadAllBytes(self.Location);
        return files;
    }
}

internal static class ShellLink
{
    internal static void Create(string path, string target, string description)
    {
        var link = (IShellLinkW)new CShellLink();
        link.SetPath(target);
        link.SetWorkingDirectory(Path.GetDirectoryName(target));
        link.SetDescription(description);
        link.SetIconLocation(target, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, true);
        Marshal.FinalReleaseComObject(link);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    // Method order is the COM contract; unused members keep their places.
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder folder, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}

internal sealed class SetupWindow : Window
{
    private readonly Installer installer;
    private readonly bool uninstall;
    private readonly StackPanel body = new StackPanel(), buttons = Ui.Line();

    internal SetupWindow(Installer target, bool remove)
    {
        installer = target;
        uninstall = remove;
        Ui.Prepare(this);
        Title = remove ? "Удаление программы" : "Установка";
        Icon = Ui.Logo();
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var logo = new Image { Source = Ui.Logo(), Width = 56, Height = 56 };
        var title = Ui.Stack(Ui.Text("ChargeGlance", 22, "Text", true), Ui.Text("Версия " + Installer.Version.ToString(2), 13, "Muted"));
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new Border { Padding = new Thickness(28, 24, 28, 24),
            Child = Ui.Stack(Ui.Line(logo, Ui.Margin(title, 16, 0, 0, 0)), Ui.Margin(body, 0, 20, 0, 20), buttons) };
        if (remove) AskUninstall(); else AskInstall();
    }

    private void Show(string text, UIElement option, params Button[] actions)
    {
        body.Children.Clear();
        body.Children.Add(Ui.Paragraph(text, "Text", 13.5));
        if (option != null) body.Children.Add(Ui.Margin(new Border { Child = option }, 0, 12, 0, 0));
        buttons.Children.Clear();
        foreach (Button action in actions) buttons.Children.Add(Ui.Margin(action, 8, 0, 0, 0));
    }

    private void AskInstall()
    {
        bool update = installer.Update;
        bool auto = installer.AutoStartByDefault;
        CheckBox option = Ui.Switch("Запускать вместе с Windows", null, auto, v => auto = v);
        Show(update ? "Программа уже установлена. Она обновится, настройки и история сохранятся."
                : "Показывает заряд мыши, наушников, геймпада и других беспроводных устройств в трее Windows. Права администратора не нужны.", option,
            Ui.Button("Отмена", null, Close),
            Ui.Button(update ? "Обновить" : "Установить", null, () => Work("Установка…", delegate
            {
                installer.Install(Installer.Payload(), auto);
                installer.Launch();
            }, "Готово. Программа запущена, её значок находится в трее рядом с часами. Если его не видно, нажмите стрелку «Показать скрытые значки» и перетащите значок на панель."), "Primary"));
    }

    private void AskUninstall()
    {
        bool data = false;
        Show("Программа будет удалена с этого компьютера.", Ui.Switch("Удалить также настройки и историю", null, false, v => data = v),
            Ui.Button("Отмена", null, Close),
            Ui.Button("Удалить", null, () => Work("Удаление…", () => installer.Uninstall(data), "Программа удалена."), "Primary"));
    }

    private async void Work(string progress, Action action, string done)
    {
        Show(progress, null);
        string error = null;
        try { await Task.Run(action); }
        catch (Exception ex) { error = ex.Message; }
        if (error == null) Show(done, null, Ui.Button("Закрыть", null, Close, "Primary"));
        else Show((uninstall ? "Не удалось удалить программу: " : "Не удалось установить программу: ") + error, null,
            Ui.Button("Закрыть", null, Close), Ui.Button("Повторить", null, delegate { if (uninstall) AskUninstall(); else AskInstall(); }, "Primary"));
    }
}

internal static class Setup
{
    [STAThread]
    private static int Main(string[] args)
    {
        var installer = Installer.Current();
        bool uninstall = args.Contains("/uninstall");
        string self = Assembly.GetExecutingAssembly().Location;
        if (uninstall && string.Equals(Path.GetDirectoryName(self), installer.Folder, StringComparison.OrdinalIgnoreCase))
        {
            // A running file cannot delete itself, so the work is done by a copy.
            string copy = Path.Combine(Path.GetTempPath(), "ChargeGlance-Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(new ProcessStartInfo(copy, "/uninstall") { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
            return 0;
        }
        if (args.Contains("/quiet"))
        {
            try
            {
                if (uninstall) installer.Uninstall(false);
                else
                {
                    installer.Install(Installer.Payload(), installer.AutoStartByDefault);
                    installer.Launch();
                }
                return 0;
            }
            catch (Exception) { return 1; }
        }
        new Application().Run(new SetupWindow(installer, uninstall));
        return 0;
    }
}
