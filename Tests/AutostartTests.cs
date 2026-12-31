using System.IO;
using DynamicIsland;

static partial class Program
{
    static int AutostartTests(string previousExe, string currentExe)
    {
        const string exe = @"C:\Новая папка\DynamicIsland.exe";
        const string old = @"C:\old\DynamicIsland.exe";
        var entry = new Autostart.Entry(null, false);
        int writes = 0;
        bool upgrade = true;
        var startup = new Autostart(exe, () => entry, cmd => { entry = new(cmd, false); writes++; }, _ => upgrade);
        startup.Reconcile();
        Check(writes == 0 && startup.Status() == Autostart.State.Off, "no startup opt-in on clean install");
        Check(startup.Toggle() == Autostart.State.On && entry.Command == $"\"{exe}\"", "quotes a path including spaces and Unicode");
        startup.Reconcile();
        Check(writes == 1, "same-path OTA upgrade is a no-op");
        Check(startup.Toggle() == Autostart.State.Off && entry.Command == null, "disable removes startup entry");
        startup.Reconcile();
        Check(writes == 2, "disabled stays disabled after relaunch");
        entry = new(old, false);
        startup.Reconcile();
        Check(writes == 3 && entry.Command == $"\"{exe}\"", "old registration follows the newer portable build");
        entry = new($"\"{old}\"", true);
        startup.Reconcile();
        Check(writes == 3 && startup.Toggle() == Autostart.State.DisabledByWindows, "Windows disable is never overridden");
        entry = new($"\"{old}\"", false);
        upgrade = false;
        startup.Reconcile();
        Check(writes == 3 && startup.Status() == Autostart.State.OtherCopy, "downgrade does not steal startup registration");
        Check(startup.Toggle() == Autostart.State.On && writes == 4, "manual selection can explicitly switch copies");
        foreach (string value in new[] { exe + ".bak", $"\"{exe}\" /custom", @"C:\tools\other.exe", "DynamicIsland.exe", @"\\host\app\DynamicIsland.exe" })
        {
            entry = new(value, false);
            startup.Reconcile();
            Check(startup.Toggle() == Autostart.State.Conflict && writes == 4, "preserve foreign and unsupported commands");
        }
        var race = new Autostart(exe, () => entry, _ => writes++, _ => { entry = new(null, false); return true; });
        entry = new(old, false);
        race.Reconcile();
        Check(writes == 4 && entry.Command == null, "a concurrent disable wins over migration");
        var denied = new Autostart(exe, () => throw new UnauthorizedAccessException(), _ => writes++, _ => true);
        Check(denied.Status() == Autostart.State.Unavailable, "registry access failure is distinct from off");
        var failed = new Autostart(exe, () => entry, _ => { }, _ => true);
        try { failed.Toggle(); throw new Exception("unconfirmed write reported success"); }
        catch (IOException) { Check(failed.Status() == Autostart.State.Off, "failed writes never show enabled"); }
        Check(File.Exists(previousExe) && File.Exists(currentExe), "both build files exist");
        Check(Autostart.IsUpgrade(previousExe, currentExe), "new preview accepted over previous preview");
        Check(!Autostart.IsUpgrade(currentExe, previousExe), "old preview rejected even when PE versions match");
        Console.WriteLine($"PASS: {_checks} startup checks; no registry writes");
        return 0;
    }
}
