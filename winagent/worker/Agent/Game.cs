using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class SmokeConfig
{
    public string UserDataDir = "";
    public string GameDir = "";
    public List<string> Launch = new();
    public Dictionary<string, string> LaunchEnv = new();
    public int RunSeconds = 360;
    public int LoadTimeoutS = 900;
    public string TestSave = "";
    public int SimSpeed = 3;
    public string ProcessName = "Cities2.exe";
    public bool KeepHarness;
    public List<string> IgnorePatterns = new();
    public int AppId = 949230;
}

public sealed class SmokeResult
{
    public bool Ran, CityLoaded;
    public JsonObject? Harness;
    public List<ModVerdict> Verdicts = new();
    public string Note = "";
    public double DurationS;
    public List<string> LogFiles = new();

    public ModVerdict? Verdict(string modId) => Verdicts.FirstOrDefault(v => v.ModId == modId);
    public bool ModOk(string modId) => Ran && CityLoaded && Verdict(modId) is { Ok: true };

    public string Summary()
    {
        var head = CityLoaded ? "city loaded" : "CITY NOT LOADED";
        var lines = new List<string> { string.Format(CultureInfo.InvariantCulture, "smoke test: {0} ({1:0}s){2}", head, DurationS, Note != "" ? " — " + Note : "") };
        lines.AddRange(Verdicts.Select(v => "  " + v.Summary()));
        return string.Join("\n", lines);
    }
}

/// <summary>
/// The in-game smoke test: the harness mod and the freshly built mods are in the local Mods
/// folder; a request file tells the harness what to do; the game starts (Cities2.exe
/// -continuelastsave with Steam's environment); the harness loads a city, lets it run, records
/// every error and quits; then the logs are judged per mod. A hung game is killed at the limit.
/// </summary>
public sealed class SmokeTester
{
    public const string HarnessName = "CS2MMTHarness";
    readonly SmokeConfig cfg;
    readonly Action<double> sleep;

    public SmokeTester(SmokeConfig cfg, Action<double> sleep) { this.cfg = cfg; this.sleep = sleep; }

    string HarnessDataDir => Path.Combine(cfg.UserDataDir, "ModsData", HarnessName);
    string ModsDir => Path.Combine(cfg.UserDataDir, "Mods");
    string LogsDir => Path.Combine(cfg.UserDataDir, "Logs");

    bool HarnessInstalled() => File.Exists(Path.Combine(ModsDir, HarnessName, HarnessName + ".dll"));

    public void RemoveHarness()
    {
        try { Directory.Delete(Path.Combine(ModsDir, HarnessName), true); } catch (Exception) { }
        try { File.Delete(Path.Combine(HarnessDataDir, "request.json")); } catch (Exception) { }
    }

    List<string> Argv()
    {
        var values = new Dictionary<string, string> { ["game_dir"] = cfg.GameDir, ["appid"] = cfg.AppId.ToString(CultureInfo.InvariantCulture), ["user_data"] = cfg.UserDataDir };
        return cfg.Launch.Select(a => FormatArg(a, values)).ToList();
    }

    /// <summary>Python's str.format with named fields only: {name} replaced, {{ and }} unescaped.</summary>
    static string FormatArg(string a, Dictionary<string, string> values)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < a.Length; i++)
        {
            char c = a[i];
            if (c == '{' && i + 1 < a.Length && a[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < a.Length && a[i + 1] == '}') { sb.Append('}'); i++; continue; }
            if (c == '{')
            {
                int end = a.IndexOf('}', i);
                if (end > i)
                {
                    var key = a.Substring(i + 1, end - i - 1);
                    if (!values.TryGetValue(key, out var v)) throw new KeyNotFoundException("unknown placeholder {" + key + "} in [game].launch");
                    sb.Append(v);
                    i = end;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    void WriteRequest(string jobId)
    {
        Directory.CreateDirectory(HarnessDataDir);
        foreach (var name in new[] { "result.json", "result.partial.json" })
            try { File.Delete(Path.Combine(HarnessDataDir, name)); } catch (Exception) { }
        var req = new JsonObject
        {
            ["version"] = 1,
            ["job"] = jobId,
            ["save"] = cfg.TestSave,
            ["run_seconds"] = cfg.RunSeconds,
            ["load_timeout_seconds"] = cfg.LoadTimeoutS,
            ["menu_wait_seconds"] = 90,
            ["sim_speed"] = cfg.SimSpeed,
            ["quit"] = true,
            ["written_at"] = Text.Now(),
        };
        File.WriteAllText(Path.Combine(HarnessDataDir, "request.json"), req.ToJsonString(Text.JsonIndented), new UTF8Encoding(false));
    }

    JsonObject? ReadJson(string name)
    {
        var p = Path.Combine(HarnessDataDir, name);
        if (!File.Exists(p)) return null;
        try { return JsonNode.Parse(File.ReadAllText(p)) as JsonObject; }
        catch (Exception) { return null; }
    }

    static bool Exited(Process p)
    {
        try { return p.HasExited; } catch (Exception) { return true; }
    }

    public SmokeResult Run(IReadOnlyList<ModSpec> mods, string jobId, Action<string> heartbeat)
    {
        if (Processes.IsRunning(cfg.ProcessName))
        {
            Processes.Kill(cfg.ProcessName);
            sleep(10);
        }
        string note;
        if (!HarnessInstalled()) note = "harness not installed; judging from the logs only";
        else
        {
            note = "";
            WriteRequest(jobId);
        }
        double start = Text.Now();
        var argv = Argv();
        Log.Info("smoke", "starting the game: " + string.Join(" ", argv));
        Process? p;
        try { p = Processes.StartDetached(argv, cfg.GameDir, cfg.LaunchEnv); }
        catch (Exception e) { return new SmokeResult { Note = "could not start the game: " + e.Message }; }
        if (p == null) return new SmokeResult { Note = "could not start the game" };
        using (p)
        {
            double limit = cfg.LoadTimeoutS + cfg.RunSeconds + 180;
            JsonObject? result = null;
            double lastBeat = 0;
            while (true)
            {
                sleep(10);
                double elapsed = Text.Now() - start;
                result = ReadJson("result.json");
                if (result != null && Text.Truthy(result, "final")) break;
                if (Exited(p) && !Processes.IsRunning(cfg.ProcessName))
                {
                    note = (note != "" ? note + "; " : "") + string.Format(CultureInfo.InvariantCulture, "game exited after {0:0}s", elapsed);
                    break;
                }
                if (elapsed > limit)
                {
                    note = (note != "" ? note + "; " : "") + "time limit reached; game killed";
                    break;
                }
                if (elapsed - lastBeat >= 60)
                {
                    lastBeat = elapsed;
                    var partial = ReadPartial();
                    heartbeat(string.Format(CultureInfo.InvariantCulture, "smoke test {0:0} min{1}", elapsed / 60, partial != "" ? ", " + partial : ""));
                }
            }
            // Give the game a minute to quit on its own, then make sure it is gone.
            for (int k = 0; k < 6; k++)
            {
                if (Exited(p) && !Processes.IsRunning(cfg.ProcessName)) break;
                sleep(10);
            }
            if (Processes.IsRunning(cfg.ProcessName))
            {
                Processes.Kill(cfg.ProcessName);
                sleep(5);
            }
            if (!Exited(p)) { try { p.Kill(true); } catch (Exception) { } }
            double duration = Text.Now() - start;
            result ??= ReadJson("result.json");
            var logs = CollectLogs(start);
            var verdicts = LogScan.Scan(logs,
                mods.Select(m => new ModLogSpec(m.Id, m.AllIdentifiers(), m.AllLogNames(), m.SmokeExpect)),
                result?["errors"] as JsonArray, cfg.IgnorePatterns);
            bool cityLoaded = result != null && Text.Truthy(result, "city_loaded");
            if (result == null) note = (note != "" ? note + "; " : "") + "no harness result";
            if (!cfg.KeepHarness)
                try { File.Delete(Path.Combine(HarnessDataDir, "request.json")); } catch (Exception) { }
            return new SmokeResult
            {
                Ran = true,
                CityLoaded = cityLoaded,
                Harness = result,
                Verdicts = verdicts,
                Note = note,
                DurationS = duration,
                LogFiles = logs.Select(l => l.Name).ToList(),
            };
        }
    }

    string ReadPartial()
    {
        var data = ReadJson("result.partial.json");
        if (data == null) return "";
        if (Text.Truthy(data, "city_loaded")) return $"city running, {(int)Text.Num(data, "error_count")} error(s) so far";
        return Text.Str(data, "phase") ?? "";
    }

    List<LogFile> CollectLogs(double since)
    {
        var paths = new List<string>();
        if (Directory.Exists(LogsDir)) paths.AddRange(Directory.GetFiles(LogsDir, "*.log").OrderBy(x => x, StringComparer.Ordinal));
        var player = Path.Combine(cfg.UserDataDir, "Player.log");
        if (File.Exists(player)) paths.Add(player);
        return LogScan.Read(paths, since);
    }
}
