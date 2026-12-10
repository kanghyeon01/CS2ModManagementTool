using System.Text;
using System.Text.Json.Nodes;
using Cs2mmt.Agent;
using Cs2mmt.Common;

namespace Cs2mmt;

/// <summary>
/// cs2mmt-worker: the PC side's job runner. The resident agent (cs2mmt-agent.exe, C) claims a job,
/// writes it to a file and starts this program with no window:
///   cs2mmt-worker run --config agent.toml --job work/claimed-ID.json
///   cs2mmt-worker selftest --config agent.toml     (prints what is missing on this PC)
///   cs2mmt-worker check --config agent.toml        (loads everything; used by the self-update)
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string? Opt(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var cmd = args.Length > 0 ? args[0] : "";
        var configPath = Opt("--config") ?? "config/agent.toml";
        try
        {
            return cmd switch
            {
                "run" => RunJob(configPath, Opt("--job") ?? throw new ArgumentException("--job FILE is required")),
                "selftest" => SelfTest(configPath),
                "check" => Check(configPath),
                "clone-mods" => CloneMods(configPath),
                _ => Usage(),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"cs2mmt-worker: {e.GetType().Name}: {e.Message}");
            try { Log.Error("worker", e.ToString()); } catch (Exception) { }
            return 2;
        }
    }

    static int Usage()
    {
        Console.Error.WriteLine("usage: cs2mmt-worker run|selftest|check|clone-mods --config agent.toml [--job FILE]");
        return 2;
    }

    static Action<double> Sleeper()
    {
        // Tests shorten every wait with CS2MMT_MAX_SLEEP (seconds).
        double cap = double.TryParse(Environment.GetEnvironmentVariable("CS2MMT_MAX_SLEEP"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : double.PositiveInfinity;
        return s => Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0, Math.Min(s, cap))));
    }

    static (Config Cfg, AgentContext Ctx) Load(string configPath, bool logToFile)
    {
        var cfg = Config.Load(configPath);
        var workspace = cfg.GetPath("agent.workspace", ".") ?? ".";
        var work = cfg.GetPath("agent.work_dir") ?? Path.Combine(workspace, "work");
        Directory.CreateDirectory(work);
        Log.Setup(logToFile ? Path.Combine(work, "agent.log") : null, cfg.Secrets());
        var registry = Registry.Load(cfg.GetPath("agent.mods_file", "mods.toml")!);
        var refs = cfg.List("controllers").OfType<Dictionary<string, object?>>()
            .Select(c => new ControllerRef(Config.ToStr(c.GetValueOrDefault("id")), Config.ToStr(c.GetValueOrDefault("url")))).ToList();
        var sleep = Sleeper();
        var clients = new Controllers(refs, cfg.Require("secrets.api_token"), sleep: sleep);
        var state = new AgentState(Path.Combine(work, "agent-state.json"));
        return (cfg, new AgentContext(cfg, registry, clients, state, Proc.Run, sleep));
    }

    static int RunJob(string configPath, string jobFile)
    {
        var (_, ctx) = Load(configPath, true);
        var data = JsonNode.Parse(File.ReadAllText(jobFile)) as JsonObject ?? throw new InvalidDataException("bad job file");
        var c = data["controller"] as JsonObject ?? throw new InvalidDataException("job file without controller");
        var job = data["job"] as JsonObject ?? throw new InvalidDataException("job file without job");
        var claimed = new ClaimedJob(new ControllerRef(Text.Str(c, "id") ?? "", Text.Str(c, "url") ?? ""), job, Text.Truthy(data, "resumed"));
        Log.Info("worker", $"running {claimed.Id} ({claimed.Kind})");
        string state;
        var dup = DuplicateOf(ctx, claimed);
        if (dup != null)
        {
            Log.Info("worker", $"job {claimed.Id} duplicates {dup}; closing it");
            ctx.Clients.Complete(claimed, "succeeded", new JsonObject { ["duplicate_of"] = dup }, "");
            state = "succeeded";
        }
        else
        {
            Power.PreventSleep();
            try
            {
                var (st, result, summary) = new JobRun(ctx, claimed).Run();
                ctx.Clients.Complete(claimed, st, result, summary);
                if (!Text.Truthy(result, "retry")) ctx.State.MarkDone(claimed.WorkKey, st, summary);
                state = st;
            }
            finally { Power.AllowSleep(); }
        }
        // Tells the resident agent the job was reported (it reports a failure itself otherwise).
        File.WriteAllText(jobFile + ".done", state, new UTF8Encoding(false));
        Log.Info("worker", $"{claimed.Id} finished: {state}");
        return 0;
    }

    static string? DuplicateOf(AgentContext ctx, ClaimedJob claimed)
    {
        if (ctx.State.Done(claimed.WorkKey) != null) return claimed.WorkKey;
        if (claimed.Kind == "game_update" && !Text.Truthy(claimed.Payload, "manual"))
            return ctx.State.GameUpdateCovered(Text.Str(claimed.Payload, "new_build"));
        return null;
    }

    static int Check(string configPath)
    {
        var (cfg, ctx) = Load(configPath, false);
        Console.WriteLine($"ok: {ctx.Registry.Mods.Count} mod(s), {cfg.List("controllers").Count} controller(s)");
        return 0;
    }

    /// <summary>Clones the registered mods that are not checked out yet (used by install.ps1).</summary>
    static int CloneMods(string configPath)
    {
        var cfg = Config.Load(configPath);
        var workspace = cfg.GetPath("agent.workspace", ".") ?? ".";
        var registry = Registry.Load(cfg.GetPath("agent.mods_file", "mods.toml")!);
        int rc = 0;
        foreach (var mod in registry.Mods)
        {
            var dir = Path.IsPathRooted(mod.Dir) ? mod.Dir : Path.Combine(workspace, mod.Dir);
            var git = new Git(dir, Proc.Run);
            if (git.Exists()) { Console.WriteLine($"  [ok] {dir}"); continue; }
            Console.WriteLine($"  cloning {mod.Repo} -> {dir}");
            try { git.Clone(mod.Repo, mod.DefaultBranch); }
            catch (GitException e) { Console.WriteLine($"  [FAIL] {e.Message}"); rc = 1; }
        }
        return rc;
    }

    /// <summary>Checks this PC's setup without running a job; prints what is missing.</summary>
    static int SelfTest(string configPath)
    {
        var (cfg, a) = Load(configPath, false);
        bool ok = true;
        void Report(string name, bool good, string detail = "")
        {
            ok &= good;
            Console.WriteLine($"{(good ? "[ OK ]" : "[FAIL]")} {name}{(detail != "" ? " — " + detail : "")}");
        }
        foreach (var p in a.Preflight()) Report("tools", false, p);
        var reach = a.Clients.Reachable();
        Report("controllers reachable", reach.Count > 0, reach.Count > 0 ? string.Join(", ", reach.Select(r => r.Id)) : "none");
        var st = a.Steam.Status();
        Report("Steam / CS2 installed", st != null, st != null ? $"build {st.BuildId}, {(st.Ready ? "ready" : st.Progress())}" : "no appmanifest");
        if (st != null)
        {
            var managed = a.ManagedDir();
            Report("game assemblies", File.Exists(Path.Combine(managed, "Game.dll")), managed);
            var exe = Publish.FindModPublisher(cfg.Str("publish.modpublisher", ""), a.GameDir());
            Report("ModPublisher.exe", exe != null, exe ?? "not found (install the modding toolchain from the game's options)");
        }
        Report("game user data", Directory.Exists(Path.Combine(a.UserData, "Mods")) || Directory.Exists(a.UserData), a.UserData);
        foreach (var mod in a.Registry.Mods)
        {
            var d = a.ModDir(mod);
            Report($"mod {mod.Id} checkout", File.Exists(Path.Combine(d, mod.Project)), d);
        }
        foreach (var name in new[] { "system_appendix.md", "game_update_fix.md", "smoke_fix.md", "bugfix.md", "triage.md" })
            Report("prompt " + name, File.Exists(Path.Combine(a.PromptsDir, name)));
        var harness = Path.Combine(a.Workspace, "harness", "CS2MMTHarness", "CS2MMTHarness.csproj");
        Report("test harness project", File.Exists(harness), harness);
        return ok ? 0 : 1;
    }
}
