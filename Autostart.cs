using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DynamicIsland;

// The Run value is the user's preference. No separate flag can resurrect a deleted entry.
sealed class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string Name = "DynamicIsland";
    const int MaxCommand = 260;
    internal enum State { Off, On, OtherCopy, DisabledByWindows, Conflict, Unavailable }
    internal readonly record struct Entry(string? Command, bool Disabled);
    readonly Func<Entry> _read;
    readonly Action<string?> _write;
    readonly string _exe;
    readonly Func<string, bool> _canMigrate;
    readonly string _command;

    internal Autostart(string exe, Func<Entry> read, Action<string?> write, Func<string, bool> canMigrate)
    {
        _exe = exe;
        _command = $"\"{exe}\"";
        _read = read;
        _write = write;
        _canMigrate = canMigrate;
    }

    public static Autostart Current { get; } = new(Environment.ProcessPath ?? "", Read, Write, CanMigrate);

    static Entry Read()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        using var approval = Registry.CurrentUser.OpenSubKey(ApprovalKey);
        object? value = run?.GetValue(Name);
        // Read only: never override Task Manager's disable flag.
        bool disabled = approval?.GetValue(Name) is byte[] { Length: >= 4 } data && data[0] is 3 or 7;
        return new(value == null ? null : value as string ?? "", disabled);
    }

    static void Write(string? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (value == null) key.DeleteValue(Name, false);
        else key.SetValue(Name, value, RegistryValueKind.String);
    }

    static bool CanMigrate(string from)
    {
        string? exe = Environment.ProcessPath;
        if (exe == null || !Path.GetFileName(exe).Equals(Updater.AssetName, StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.ChangeExtension(exe, ".runtimeconfig.json"))
            || exe.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
            || exe.StartsWith(UpdateHandoff.UpdatesRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        return IsUpgrade(from, exe);
    }

    internal static bool IsUpgrade(string from, string exe)
    {
        if (!File.Exists(from)) return true;
        var old = FileVersionInfo.GetVersionInfo(from);
        var current = FileVersionInfo.GetVersionInfo(exe);
        if (current.ProductName != Name || old.ProductName != current.ProductName || old.OriginalFilename != current.OriginalFilename) return false;
        // A preview can share its PE file version with both the previous release
        // and several newer previews. Compare the informational version first.
        static (Version Version, int Build) Order(FileVersionInfo info)
        {
            var parts = (info.ProductVersion ?? "").Split('+')[0].Split('-', 2);
            if (!Version.TryParse(parts[0], out var version))
                version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            int build = parts.Length == 1 ? int.MaxValue : int.TryParse(parts[1].Split('.')[^1], out int n) ? n : 0;
            return (version, build);
        }
        return Order(current).CompareTo(Order(old)) >= 0;
    }

    State Inspect(Entry entry, out string path)
    {
        path = "";
        if (entry.Command == null) return State.Off;
        string raw = entry.Command.Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1];
        // Our legacy commands consist of one path, with no arguments.
        if (raw.Contains('"') || !Path.IsPathFullyQualified(raw) || !Path.GetExtension(raw).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.Contains(".exe ", StringComparison.OrdinalIgnoreCase))
            return State.Conflict;
        path = Path.GetFullPath(raw);
        bool here = path.Equals(_exe, StringComparison.OrdinalIgnoreCase);
        if (!here && !Path.GetFileName(path).Equals(Updater.AssetName, StringComparison.OrdinalIgnoreCase)) return State.Conflict;
        return entry.Disabled ? State.DisabledByWindows : here ? State.On : State.OtherCopy;
    }

    public State Status()
    {
        try { return Inspect(_read(), out _); }
        catch (Exception) { return State.Unavailable; }
    }

    public void Reconcile()
    {
        try
        {
            var entry = _read();
            var state = Inspect(entry, out string from);
            if (state == State.OtherCopy && _canMigrate(from) && _command.Length <= MaxCommand && _read() == entry)
                _write(_command);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public State Toggle()
    {
        var entry = _read();
        var state = Inspect(entry, out _);
        if (state is State.Conflict or State.DisabledByWindows) return state;
        bool enable = state != State.On;
        if (enable && (!Path.IsPathFullyQualified(_exe) || !_exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || _command.Length > MaxCommand))
            throw new InvalidOperationException("Invalid Windows startup command.");
        if (_read() != entry) return Status();
        _write(enable ? _command : null);
        var actual = Status();
        if (actual != (enable ? State.On : State.Off) && actual != State.DisabledByWindows)
            throw new IOException("Windows did not save the requested startup state.");
        return actual;
    }
}
