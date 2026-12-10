using System.Diagnostics;
using System.Globalization;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class AppStatus
{
    public const int StateFullyInstalled = 4;
    // Update required / running / paused / started, validating, adding files, preallocating,
    // downloading, staging, committing.
    public const long BusyMask = 2 | 256 | 512 | 1024 | 131072 | 262144 | 524288 | 1048576 | 2097152 | 4194304;

    public int AppId;
    public string BuildId = "";
    public long StateFlags;
    public string InstallDir = "";
    public string Library = "";
    public string Manifest = "";
    public long BytesToDownload, BytesDownloaded;
    public string TargetBuildId = "";

    public bool Ready => (StateFlags & StateFullyInstalled) != 0 && (StateFlags & BusyMask) == 0;
    public string GameDir => Path.Combine(Library, "steamapps", "common", InstallDir);

    public string Progress() => BytesToDownload != 0
        ? string.Format(CultureInfo.InvariantCulture, "{0:0}% of {1:0.0} GB", 100.0 * BytesDownloaded / Math.Max(1, BytesToDownload), BytesToDownload / 1e9)
        : $"flags {StateFlags}";
}

/// <summary>Processes by image name (Windows), or by a script argument's file name (the tests on Linux).</summary>
public static class Processes
{
    static List<int> PosixPids(string image)
    {
        var pids = new List<int>();
        int me = Environment.ProcessId;
        string[] entries;
        try { entries = Directory.GetDirectories("/proc").Select(Path.GetFileName).ToArray()!; }
        catch (Exception) { return pids; }
        foreach (var e in entries)
        {
            if (!int.TryParse(e, out var pid) || pid == me) continue;
            try
            {
                var raw = File.ReadAllBytes($"/proc/{e}/cmdline");
                var args = System.Text.Encoding.UTF8.GetString(raw).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (args.Take(3).Any(a => Path.GetFileName(a) == image)) pids.Add(pid);
            }
            catch (Exception) { }
        }
        return pids;
    }

    public static bool IsRunning(string image)
    {
        if (!OperatingSystem.IsWindows()) return PosixPids(image).Count > 0;
        var name = Path.GetFileNameWithoutExtension(image);
        var procs = Process.GetProcessesByName(name);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    public static void Kill(string image)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image)))
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                p.Dispose();
            }
            return;
        }
        foreach (var pid in PosixPids(image))
        {
            try { using var p = Process.GetProcessById(pid); p.Kill(true); } catch (Exception) { }
        }
    }

    /// <summary>Starts a program without waiting for it and without a console window.</summary>
    public static Process? StartDetached(IReadOnlyList<string> argv, string? cwd = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo { FileName = argv[0], UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        if (cwd != null) psi.WorkingDirectory = cwd;
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        return Process.Start(psi);
    }
}

/// <summary>
/// Steam on the PC: where the game is, which build is installed (appmanifest_&lt;appid&gt;.acf:
/// buildid and the StateFlags bit field), and starting Steam so it updates the game.
/// </summary>
public sealed class SteamLocator
{
    public string? Root;
    public string? Exe;
    public int AppId;
    readonly Runner run;

    public SteamLocator(string? root, string? exe, int appId, Runner run)
    {
        Root = root ?? FindRoot();
        Exe = exe ?? (Root != null ? Path.Combine(Root, "steam.exe") : null);
        AppId = appId;
        this.run = run;
    }

    static string? FindRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var (hive, key, name) in new[]
            {
                (Microsoft.Win32.Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            })
            {
                try
                {
                    using var k = hive.OpenSubKey(key);
                    if (k?.GetValue(name) is string v && v != "") return v;
                }
                catch (Exception) { }
            }
            var def = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)", "Steam");
            return Directory.Exists(def) ? def : null;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var p in new[] { Path.Combine(home, ".steam", "steam"), Path.Combine(home, ".local", "share", "Steam") })
            if (Directory.Exists(p)) return p;
        return null;
    }

    public List<string> Libraries()
    {
        if (Root == null) return new List<string>();
        var libs = new List<string> { Root };
        var lf = Path.Combine(Root, "steamapps", "libraryfolders.vdf");
        if (File.Exists(lf))
        {
            Dictionary<string, object> data;
            try { data = Vdf.Parse(File.ReadAllText(lf)); }
            catch (VdfException e) { Log.Warn("steam", "libraryfolders.vdf: " + e.Message); data = new(); }
            if (Vdf.GetCi(data, "libraryfolders") is Dictionary<string, object> folders)
                foreach (var (key, entry) in folders)
                {
                    if (entry is Dictionary<string, object> d && Vdf.GetCi(d, "path") is string p && p != "") libs.Add(p);
                    else if (entry is string s && key.All(char.IsAsciiDigit)) libs.Add(s); // very old format
                }
        }
        var seen = new HashSet<string>();
        var o = new List<string>();
        foreach (var l in libs)
            if (seen.Add(l.ToLowerInvariant().TrimEnd('\\', '/'))) o.Add(l);
        return o;
    }

    public string? ManifestPath()
    {
        foreach (var lib in Libraries())
        {
            var p = Path.Combine(lib, "steamapps", $"appmanifest_{AppId}.acf");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public AppStatus? Status()
    {
        var mp = ManifestPath();
        return mp == null ? null : ParseManifest(mp, AppId);
    }

    public void Start(IReadOnlyList<string>? args = null)
    {
        if (Exe == null || !File.Exists(Exe)) throw new InvalidOperationException("steam.exe not found; set [steam].exe in agent.toml");
        if (Processes.IsRunning("steam.exe")) return;
        var argv = new List<string> { Exe };
        argv.AddRange(args ?? new[] { "-silent" });
        using var p = Processes.StartDetached(argv);
    }

    public void Restart(IReadOnlyList<string>? args, Action<double> sleep)
    {
        if (Exe != null && File.Exists(Exe) && Processes.IsRunning("steam.exe"))
        {
            run(new[] { Exe, "-shutdown" }, timeoutS: 60);
            for (int k = 0; k < 24; k++)
            {
                if (!Processes.IsRunning("steam.exe")) break;
                sleep(5);
            }
        }
        Start(args);
    }

    public static AppStatus ParseManifest(string path, int appId)
    {
        var data = Vdf.Parse(File.ReadAllText(path));
        var st = Vdf.GetCi(data, "AppState") as Dictionary<string, object> ?? new();
        long Num(string key)
        {
            var v = Vdf.GetCi(st, key) as string ?? "0";
            return v.Length > 0 && v.All(char.IsAsciiDigit) ? long.Parse(v, CultureInfo.InvariantCulture) : 0;
        }
        return new AppStatus
        {
            AppId = appId,
            BuildId = Vdf.GetCi(st, "buildid") as string ?? "",
            StateFlags = Num("StateFlags"),
            InstallDir = Vdf.GetCi(st, "installdir") as string ?? "",
            Library = Path.GetDirectoryName(Path.GetDirectoryName(path)!)!,
            Manifest = path,
            BytesToDownload = Num("BytesToDownload"),
            BytesDownloaded = Num("BytesDownloaded"),
            TargetBuildId = Vdf.GetCi(st, "TargetBuildID") as string ?? "",
        };
    }
}
