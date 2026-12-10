using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class CancelledException : Exception
{
    public CancelledException(string message) : base(message) { }
}

public sealed class JobFailedException : Exception
{
    public JobFailedException(string message) : base(message) { }
}

public sealed class ModOutcome
{
    public string ModId;
    public string BaseCommit = "";
    public bool? BuiltBefore;
    public bool BuildOk;
    public bool? SmokeOk;
    public JsonArray ClaudeSessions = new();
    public bool Changed;
    public string? Policy;
    public bool? PolicyOk;
    public JsonObject? Release;
    public string? Branch, Commit;
    public bool? Published;
    public string Status = "pending";
    public List<string> Notes = new();
    public List<string> ChangelogEn = new(), ChangelogKo = new();
    public string? MetadataGameVersion;
    public string ReplyEn = "";

    public ModOutcome(string modId) { ModId = modId; }

    public string? ReleaseValue(string key) => Text.Str(Release, key);

    public JsonObject ToJson() => new()
    {
        ["mod_id"] = ModId,
        ["base_commit"] = BaseCommit,
        ["built_before"] = BuiltBefore,
        ["build_ok"] = BuildOk,
        ["smoke_ok"] = SmokeOk,
        ["claude_sessions"] = ClaudeSessions.DeepClone(),
        ["changed"] = Changed,
        ["policy"] = Policy,
        ["policy_ok"] = PolicyOk,
        ["release"] = Release?.DeepClone(),
        ["branch"] = Branch,
        ["commit"] = Commit,
        ["published"] = Published,
        ["status"] = Status,
        ["notes"] = Text.StrArray(Notes),
        ["changelog_en"] = Text.StrArray(ChangelogEn),
        ["changelog_ko"] = Text.StrArray(ChangelogKo),
        ["metadata_game_version"] = MetadataGameVersion,
        ["reply_en"] = ReplyEn,
    };
}

/// <summary>Keeping Windows awake while the worker runs a job.</summary>
public static class Power
{
    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    public static void PreventSleep()
    {
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(0x80000000 | 0x1 | 0x2);
    }

    public static void AllowSleep()
    {
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(0x80000000);
    }
}

/// <summary>Everything a job needs: config, registry, paths and the tools.</summary>
public sealed class AgentContext
{
    public static readonly string[] DefaultAssemblies =
    {
        "Game", "Colossal.Core", "Colossal.Collections", "Colossal.IO.AssetDatabase", "Colossal.Localization",
        "Colossal.Logging", "Colossal.Mathematics", "Colossal.UI.Binding", "Colossal.UI",
    };

    public readonly Config Cfg;
    public readonly Registry Registry;
    public readonly Controllers Clients;
    public readonly AgentState State;
    public readonly Runner Run;
    public readonly Action<double> Sleep;
    public readonly string HostId, Workspace, ModsRoot, WorkRoot, CacheDir, PromptsDir, UserData;
    public readonly int AppId;
    public readonly SteamLocator Steam;
    public readonly Dictionary<string, object?> PolicyCfg;

    public AgentContext(Config cfg, Registry registry, Controllers clients, AgentState state, Runner run, Action<double> sleep)
    {
        Cfg = cfg; Registry = registry; Clients = clients; State = state; Run = run; Sleep = sleep;
        HostId = cfg.Str("agent.host_id", "main-pc");
        Workspace = cfg.GetPath("agent.workspace", ".") ?? ".";
        ModsRoot = Path.Combine(Workspace, cfg.Str("agent.mods_root", "mods"));
        WorkRoot = cfg.GetPath("agent.work_dir") ?? Path.Combine(Workspace, "work");
        CacheDir = cfg.GetPath("agent.cache_dir") ?? Path.Combine(Workspace, "cache");
        PromptsDir = cfg.GetPath("agent.prompts_dir") ?? Path.Combine(Workspace, "prompts");
        UserData = cfg.GetPath("game.user_data_dir", "%USERPROFILE%/AppData/LocalLow/Colossal Order/Cities Skylines II") ?? ".";
        AppId = cfg.Int("game.appid", 949230);
        Steam = new SteamLocator(cfg.GetPath("steam.root"), cfg.GetPath("steam.exe"), AppId, run);
        PolicyCfg = cfg.Section("policy");
    }

    public string ModDir(ModSpec mod) => Path.IsPathRooted(mod.Dir) ? mod.Dir : Path.Combine(Workspace, mod.Dir);

    public string Rel(string p)
    {
        var full = Path.GetFullPath(p);
        var ws = Path.GetFullPath(Workspace).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (full.StartsWith(ws, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return full[ws.Length..].Replace('\\', '/');
        return p.Replace('\\', '/');
    }

    public Git Git(ModSpec mod, string? logFile = null) =>
        new(ModDir(mod), Run, Cfg.Str("git.author_name", ""), Cfg.Str("git.author_email", ""), logFile, Sleep);

    public string GameDir()
    {
        var configured = Cfg.GetPath("game.install_dir");
        if (configured != null) return configured;
        var st = Steam.Status() ?? throw new JobFailedException("Cities: Skylines II is not installed in any Steam library (set [game].install_dir)");
        return st.GameDir;
    }

    public string ManagedDir() => Decompile.ManagedDirOf(GameDir());

    public Dictionary<string, string> BuildProps(ModSpec mod)
    {
        var p = new Dictionary<string, string> { ["CS2ManagedPath"] = ManagedDir(), ["CS2LocalModsPath"] = Path.Combine(UserData, "Mods") };
        foreach (var (k, v) in mod.ExtraBuildProps) p[k] = v;
        return p;
    }

    public BuildResult BuildMod(ModSpec mod, string? logFile)
    {
        var project = Path.Combine(ModDir(mod), mod.Project);
        if (!File.Exists(project)) throw new JobFailedException($"{mod.Id}: project {project} not found");
        return Build.DotnetBuild(project, Run, Cfg.Str("build.configuration", "Release"), BuildProps(mod), Cfg.Str("build.dotnet", "dotnet"),
            logFile, Cfg.Num("build.timeout_minutes", 15) * 60);
    }

    public BuildResult BuildHarness(string? logFile)
    {
        var project = Path.Combine(Workspace, "harness", Agent.SmokeTester.HarnessName, Agent.SmokeTester.HarnessName + ".csproj");
        var props = new Dictionary<string, string> { ["CS2ManagedPath"] = ManagedDir(), ["CS2LocalModsPath"] = Path.Combine(UserData, "Mods") };
        return Build.DotnetBuild(project, Run, "Release", props, Cfg.Str("build.dotnet", "dotnet"), logFile);
    }

    public ClaudeRunner Claude()
    {
        var s = Cfg.Section("secrets");
        string? Sec(string k) => s.TryGetValue(k, out var v) && v != null && Config.ToStr(v) != "" ? Config.ToStr(v) : null;
        var env = new Dictionary<string, string?>();
        var oauth = Sec("claude_oauth_token");
        var key = Sec("anthropic_api_key");
        if (oauth != null) env["CLAUDE_CODE_OAUTH_TOKEN"] = oauth;
        if (key != null) env["ANTHROPIC_API_KEY"] = key;
        else if (oauth != null)
        {
            // Claude Code prefers an API key over the subscription token: a stray ANTHROPIC_API_KEY
            // on this PC would bill the Console account instead of the plan.
            env["ANTHROPIC_API_KEY"] = null;
            env["ANTHROPIC_AUTH_TOKEN"] = null;
        }
        foreach (var (k, v) in Cfg.Section("claude.env")) env[k] = Config.ToStr(v);
        var effort = Cfg.Str("claude.effort", "");
        return new ClaudeRunner(Cfg.Str("claude.executable", "claude"), env, WorkRoot, Run,
            Cfg.Str("claude.model", "opus"), Cfg.Str("claude.fallback_model", "sonnet"), effort == "" ? null : effort);
    }

    public string Prompt(string name) => File.ReadAllText(Path.Combine(PromptsDir, name), Encoding.UTF8);

    public Agent.SmokeTester NewSmokeTester()
    {
        var env = new Dictionary<string, string>();
        var le = Cfg.Get("game.launch_env");
        if (le is Dictionary<string, object?> d) foreach (var (k, v) in d) env[k] = Config.ToStr(v);
        else
        {
            var id = AppId.ToString(CultureInfo.InvariantCulture);
            env["SteamAppId"] = id; env["SteamGameId"] = id; env["SteamOverlayGameId"] = id;
        }
        var sc = new SmokeConfig
        {
            UserDataDir = UserData,
            GameDir = GameDir(),
            Launch = Cfg.StrList("game.launch", new[] { "{game_dir}/Cities2.exe", "-continuelastsave" }),
            LaunchEnv = env,
            RunSeconds = (int)(Cfg.Num("game.smoke_minutes", 6) * 60),
            LoadTimeoutS = (int)(Cfg.Num("game.load_timeout_minutes", 12) * 60),
            TestSave = Cfg.Str("game.test_save", ""),
            SimSpeed = Cfg.Int("game.sim_speed", 3),
            ProcessName = Cfg.Str("game.process_name", "Cities2.exe"),
            IgnorePatterns = Cfg.StrList("game.ignore_log_patterns"),
            AppId = AppId,
        };
        return new Agent.SmokeTester(sc, Sleep);
    }

    public List<string> Preflight()
    {
        var problems = new List<string>();
        foreach (var (exe, what) in new[] { (Cfg.Str("build.dotnet", "dotnet"), "the .NET SDK"), ("git", "Git"), (Cfg.Str("claude.executable", "claude"), "Claude Code") })
        {
            var r = Run(new[] { exe, "--version" }, null, 60);
            if (!r.Ok) problems.Add($"{what} ({exe}) is not working: {r.Tail(3)}");
        }
        var s = Cfg.Section("secrets");
        bool Has(string k) => s.TryGetValue(k, out var v) && v != null && Config.ToStr(v) != "";
        if (!Has("claude_oauth_token") && !Has("anthropic_api_key"))
            problems.Add("no Claude credential in secrets (claude_oauth_token or anthropic_api_key)");
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(Workspace));
            if (root != null)
            {
                var free = new DriveInfo(root).AvailableFreeSpace / 1e9;
                if (free < Cfg.Num("agent.min_free_gb", 10)) problems.Add(string.Format(CultureInfo.InvariantCulture, "only {0:0.0} GB free on the workspace drive", free));
            }
        }
        catch (Exception) { }
        return problems;
    }

    public List<string> Assemblies() => Cfg.StrList("decompile.assemblies", DefaultAssemblies);
}

/// <summary>
/// What the worker does for each kind of job (game_update, bugfix, publish_approved, maintenance,
/// rehearsal, triage). Deterministic steps (git, build, version, upload) are done here; Claude only
/// edits source files, inside a permission sandbox, and its result is checked before it can ship.
/// </summary>
public sealed class JobRun
{
    public static readonly Dictionary<string, string> StatusKo = new()
    {
        ["ok_unchanged"] = "변경 없음, 정상 동작",
        ["released"] = "수정 후 배포 완료",
        ["awaiting_approval"] = "수정 완료, 승인 대기",
        ["metadata_updated"] = "게임 버전 표기만 갱신",
        ["failed"] = "실패",
        ["skipped"] = "건너뜀",
        ["blocked"] = "정책 검사에 걸려 보류",
        ["no_fix"] = "수정하지 않음",
        ["pending"] = "미완료",
        ["built"] = "빌드·테스트 통과",
    };

    public static JsonObject FixSchema() => (JsonObject)JsonNode.Parse("""
    {"type":"object","properties":{
      "status":{"type":"string","enum":["fixed","no_change_needed","cannot_fix","needs_owner"]},
      "summary_en":{"type":"string"},"summary_ko":{"type":"string"},
      "changes":{"type":"array","items":{"type":"object","properties":{"file":{"type":"string"},"what":{"type":"string"}},"required":["file","what"]}},
      "changelog_en":{"type":"array","items":{"type":"string"}},"changelog_ko":{"type":"array","items":{"type":"string"}},
      "behavior_changed":{"type":"boolean"},"risk":{"type":"string","enum":["low","medium","high"]},
      "build_passed":{"type":"boolean"},"add_game_references":{"type":"array","items":{"type":"string"}},
      "notes_for_owner":{"type":"string"},"reply_en":{"type":"string"}},
     "required":["status","summary_en","summary_ko","changelog_en","changelog_ko","behavior_changed","risk","build_passed"]}
    """)!;

    static JsonObject PingSchema() => (JsonObject)JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"]}""")!;

    readonly AgentContext a;
    readonly ClaimedJob claimed;
    readonly JsonObject payload;
    readonly string work;
    readonly string logFile;
    readonly Dictionary<string, ModOutcome> outcomes = new();
    readonly List<string> order = new();
    readonly List<string> notes = new();
    readonly List<double> costs = new();
    readonly Dictionary<string, HashSet<string>> toolEdited = new();
    GameVersion? gameVersion;
    string? installedBuild;
    SmokeResult? smoke;
    bool retryLater;
    JsonObject? extraResult;

    public JobRun(AgentContext a, ClaimedJob claimed)
    {
        this.a = a;
        this.claimed = claimed;
        payload = (JsonObject)claimed.Payload.DeepClone();
        work = Path.Combine(a.WorkRoot, claimed.Id);
        Directory.CreateDirectory(work);
        logFile = Path.Combine(work, "job.log");
        gameVersion = Versioning.ParseGameVersion(Text.Str(payload, "game_version_hint"));
    }

    string P(string key) => Text.Str(payload, key) ?? "";

    void Stage(string name, string message = "")
    {
        Log.Info("pipeline", $"[{claimed.Id}] {name} {message}");
        if (a.Clients.Heartbeat(claimed, name, message)) throw new CancelledException($"cancelled by the owner during '{name}'");
    }

    ModOutcome Outcome(ModSpec mod) => Outcome(mod.Id);

    ModOutcome Outcome(string id)
    {
        if (!outcomes.TryGetValue(id, out var o)) { o = new ModOutcome(id); outcomes[id] = o; order.Add(id); }
        return o;
    }

    ModOutcome? Existing(string id) => outcomes.TryGetValue(id, out var o) ? o : null;

    public (string State, JsonObject Result, string Summary) Run()
    {
        Log.AddJobFile(logFile);
        try
        {
            string summary = claimed.Kind switch
            {
                "game_update" => RunGameUpdate(),
                "bugfix" => RunBugfix(),
                "publish_approved" => RunPublishApproved(),
                "maintenance" => RunMaintenance(),
                "rehearsal" => RunRehearsal(),
                "triage" => RunTriage(),
                _ => throw new JobFailedException($"this agent does not know job kind '{claimed.Kind}'"),
            };
            // A change held back by the policy gate leaves the mod broken for players: that is a failure.
            var state = outcomes.Values.Any(o => o.Status is "failed" or "blocked") ? "failed" : "succeeded";
            return (state, Result(), summary);
        }
        catch (CancelledException e)
        {
            var r = Result(); r["error"] = e.Message;
            return ("cancelled", r, "취소됨: " + e.Message);
        }
        catch (Exception e)
        {
            Log.Error("pipeline", $"job {claimed.Id} failed: {e}");
            var name = e is JobFailedException ? "JobFailed" : e is GitException ? "GitError" : e.GetType().Name;
            var err = $"{name}: {e.Message}";
            var r = Result(); r["error"] = err; r["trace"] = Text.Right(e.ToString(), 4000);
            return ("failed", r, $"실패: {err}\n{ModLines()}");
        }
        finally
        {
            Log.RemoveJobFile(logFile);
        }
    }

    JsonObject Result()
    {
        var mods = new JsonObject();
        foreach (var id in order) mods[id] = outcomes[id].ToJson();
        var o = new JsonObject
        {
            ["mods"] = mods,
            ["notes"] = Text.StrArray(notes),
            ["installed_build"] = installedBuild,
            ["game_version"] = gameVersion?.ToString(),
            ["cost_usd"] = costs.Count > 0 ? Math.Round(costs.Sum(), 2) : null,
            ["work_dir"] = work,
        };
        if (smoke != null) o["smoke"] = smoke.Summary();
        if (retryLater) o["retry"] = true;
        if (extraResult != null) foreach (var (k, v) in extraResult) o[k] = v?.DeepClone();
        return o;
    }

    string ModLines()
    {
        var lines = new List<string>();
        foreach (var mod in a.Registry.Mods)
        {
            var o = Existing(mod.Id);
            if (o == null) continue;
            var t = $"- {mod.DisplayName}: {(StatusKo.TryGetValue(o.Status, out var ko) ? ko : o.Status)}";
            if (o.Release != null) t += $" {Text.Py(o.ReleaseValue("old_version"))} → {Text.Py(o.ReleaseValue("new_version"))}";
            if (o.Notes.Count > 0) t += $" ({string.Join("; ", o.Notes.TakeLast(3))})";
            lines.Add(t);
        }
        if (costs.Count > 0) lines.Add(string.Format(CultureInfo.InvariantCulture, "Claude 사용량 추정: ${0:0.00}", costs.Sum()));
        return string.Join("\n", lines);
    }

    // ------------------------------------------------------------------ shared steps

    static bool IsDigits(string? s) => !string.IsNullOrEmpty(s) && s.All(char.IsAsciiDigit);

    /// <summary>Starts Steam and waits until the game is at target (or newer) and ready; without a
    /// target, until Steam has been idle for settle seconds.</summary>
    AppStatus EnsureSteamAndBuild(string? target, double? settleS = null)
    {
        double settle = settleS ?? a.Cfg.Num("steam.idle_settle_seconds", 120);
        var st = a.Steam.Status() ?? throw new JobFailedException($"CS2 is not installed (no appmanifest_{a.AppId}.acf)");
        var assemblies = a.Assemblies();
        try { Decompile.BackupManaged(Decompile.ManagedDirOf(st.GameDir), st.BuildId, a.CacheDir, assemblies); }
        catch (IOException e) { notes.Add("could not back up the game DLLs: " + e.Message); }
        catch (UnauthorizedAccessException e) { notes.Add("could not back up the game DLLs: " + e.Message); }
        Stage("steam", $"installed build {st.BuildId}, waiting for {target ?? "the latest"}");
        a.Steam.Start(a.Cfg.StrList("steam.start_args", new[] { "-silent" }));
        double timeout = a.Cfg.Num("steam.update_timeout_minutes", 120) * 60;
        double start = Text.Now();
        bool restarted = false;
        double? settledSince = null;
        while (true)
        {
            st = a.Steam.Status() ?? st;
            bool reached = target == null || (IsDigits(st.BuildId) && IsDigits(target) && decimal.Parse(st.BuildId) >= decimal.Parse(target)) || st.BuildId == target;
            if (reached && st.Ready)
            {
                if (target != null) break;
                settledSince ??= Text.Now();
                if (Text.Now() - settledSince >= settle) break;
            }
            else settledSince = null;
            double elapsed = Text.Now() - start;
            if (elapsed > timeout)
            {
                retryLater = true;
                throw new JobFailedException($"Steam did not install build {target} within {(int)(timeout / 60)} min (installed {st.BuildId}, {st.Progress()}). Is Steam logged in and allowed to update?");
            }
            if (!restarted && elapsed > 900 && !reached && (st.StateFlags & AppStatus.BusyMask) == 0)
            {
                restarted = true;
                notes.Add("Steam restarted to pick up the update");
                a.Steam.Restart(null, a.Sleep);
            }
            Stage("steam", $"build {st.BuildId}, {st.Progress()}");
            a.Sleep(30);
        }
        installedBuild = st.BuildId;
        try { Decompile.BackupManaged(Decompile.ManagedDirOf(st.GameDir), st.BuildId, a.CacheDir, assemblies); }
        catch (Exception) { }
        return st;
    }

    void SyncMods(IEnumerable<ModSpec> mods)
    {
        foreach (var mod in mods)
        {
            var o = Outcome(mod);
            var g = a.Git(mod, logFile);
            if (!g.Exists())
            {
                Stage("clone", mod.Id);
                g.Clone(mod.Repo.EndsWith(".git") ? mod.Repo : mod.Repo + ".git", mod.DefaultBranch);
            }
            else if (!g.IsClean())
            {
                // Leftovers of an interrupted job: keep them, but out of the way.
                StashLeftovers(mod);
                o.Notes.Add("작업 폴더에 남은 변경을 git stash로 보관함");
            }
            try { if (g.CurrentBranch() != mod.DefaultBranch) g.Checkout(mod.DefaultBranch); }
            catch (GitException) { }
            o.BaseCommit = g.Sync(mod.DefaultBranch);
        }
    }

    void StashLeftovers(ModSpec mod)
    {
        // Through a commit-identity-aware git call so the stash works without a global user.email.
        var g = a.Git(mod, logFile);
        try { g.Stash($"cs2mmt {claimed.Id} leftover"); } catch (GitException) { }
    }

    string? ApiDiffDir(string? oldBuild, string? newBuild, List<ModSpec> mods)
    {
        if (!a.Cfg.Bool("decompile.enabled", true) || string.IsNullOrEmpty(oldBuild) || string.IsNullOrEmpty(newBuild) || oldBuild == newBuild) return null;
        var oldDlls = Path.Combine(a.CacheDir, "managed", oldBuild);
        if (!File.Exists(Path.Combine(oldDlls, "MANIFEST.json")))
        {
            notes.Add("no copy of the old build's DLLs; Claude works from the compiler errors only");
            return null;
        }
        var assemblies = a.Assemblies();
        var ilspy = a.Cfg.Str("decompile.ilspycmd", "ilspycmd");
        var timeout = a.Cfg.Num("decompile.timeout_minutes", 30) * 60;
        Stage("decompile", $"build {oldBuild} and {newBuild}");
        var oldTree = Decompile.Run(oldDlls, oldBuild, a.CacheDir, assemblies, a.Run, ilspy, a.ManagedDir(), timeout, logFile);
        var newTree = Decompile.Run(a.ManagedDir(), newBuild, a.CacheDir, assemblies, a.Run, ilspy, a.ManagedDir(), timeout, logFile);
        if (oldTree == null || newTree == null)
        {
            notes.Add("decompiling failed (is ilspycmd installed?); no API diff");
            return null;
        }
        var ids = ApiDiff.CollectIdentifiers(mods.Select(a.ModDir));
        var rep = ApiDiff.DiffTrees(oldTree, newTree, ids, a.Run);
        var o = Path.Combine(work, "api-diff");
        ApiDiff.WriteReport(rep, o, oldBuild, newBuild, oldTree, newTree);
        notes.Add($"API diff: {rep.RelevantChanged.Count} relevant changed types, {rep.RelevantRemoved.Count} removed");
        return o;
    }

    /// <summary>One Claude session that edits only mod's folder. Returns its structured result.</summary>
    JsonObject? ClaudeFix(ModSpec mod, string template, Dictionary<string, object?> values0, string label, int? maxChangedLines = null)
    {
        var o = Outcome(mod);
        var modRel = a.Rel(a.ModDir(mod));
        var projects = a.Registry.Mods.Select(m => $"{a.Rel(a.ModDir(m))}/{m.Project}");
        var allowed = ClaudeRunner.FixTools.Concat(ClaudeRunner.ModSessionRules(modRel, projects)).ToList();
        var values = new Dictionary<string, object?>(values0);
        void Def(string k, object? v) { if (!values.ContainsKey(k)) values[k] = v; }
        Def("MOD_ID", mod.Id);
        Def("MOD_NAME", mod.DisplayName);
        Def("MOD_DIR", modRel);
        Def("PROJECT", $"{modRel}/{mod.Project}");
        Def("BUILD_COMMAND", $"dotnet build {modRel}/{mod.Project} -c Release -nologo -v:minimal " +
            string.Join(" ", a.BuildProps(mod).Select(kv => $"\"-p:{kv.Key}={kv.Value}\"")));
        Def("MOD_NOTES", mod.Notes != "" ? mod.Notes : "(none)");
        var deps = string.Join(", ", mod.DependsOn.Select(d => $"{d} ({a.Rel(a.ModDir(a.Registry.Get(d)))})"));
        Def("DEPENDENCIES", deps != "" ? deps : "(none)");
        var dependents = string.Join(", ", a.Registry.DependentsOf(mod.Id));
        Def("DEPENDENTS", dependents != "" ? dependents : "(none)");
        Def("MAX_CHANGED_LINES", maxChangedLines ?? (int)NumOf(a.PolicyCfg, "max_changed_lines", 1500));
        Def("API_DIFF", "(not available in this run)");
        Def("DECOMPILED_NEW", "(not available in this run)");
        Def("ATTEMPT", 1);
        var prompt = Text.RenderTemplate(template, values);
        if (values.TryGetValue("BUILD_ERRORS", out var be) && be is string bes && bes != "" && !template.Contains("${BUILD_ERRORS}"))
            prompt += $"\n\n## The build fails after the previous attempt\n\n```\n{bes}\n```\n\nFix these errors as part of this task.";
        bool resumeMode = a.Cfg.Str("claude.session_mode", "fresh") == "resume";
        var budget = a.Cfg.Num("claude.max_budget_usd", 0);
        var task = new ClaudeTask
        {
            Name = $"cs2mmt-{claimed.Id}-{mod.Id}-{label}",
            Prompt = prompt,
            Cwd = a.Workspace,
            Schema = FixSchema(),
            AllowedTools = allowed,
            DisallowedTools = ClaudeRunner.FixDeny.ToList(),
            MaxTurns = a.Cfg.Int("claude.max_turns", 150),
            TimeoutS = (int)(a.Cfg.Num("claude.fix_timeout_minutes", 90) * 60),
            SystemPromptFile = Path.Combine(a.PromptsDir, "system_appendix.md"),
            ResumeSession = resumeMode ? a.State.SessionFor("mod:" + mod.Id) : null,
            MaxBudgetUsd = budget > 0 ? budget : null,
            LogFile = Path.Combine(work, $"claude-{mod.Id}-{label}.log"),
        };
        Stage("claude " + label, mod.Id);
        var res = a.Claude().Run(task);
        if (res.CostUsd is double c && c != 0) costs.Add(c);
        if (resumeMode) a.State.SetSession("mod:" + mod.Id, res.SessionId);
        if (!res.Ok && res.Error != null && Regex.IsMatch(res.Error, "rate.?limit|overloaded|usage limit|429|529", RegexOptions.IgnoreCase)) retryLater = true;
        o.ClaudeSessions.Add(new JsonObject
        {
            ["label"] = label, ["ok"] = res.Ok, ["error"] = res.Error, ["session_id"] = res.SessionId, ["turns"] = res.NumTurns,
            ["cost_usd"] = res.CostUsd, ["result"] = res.Structured?.DeepClone(), ["denied"] = res.PermissionDenials.Count,
        });
        if (!res.Ok)
        {
            o.Notes.Add("Claude 세션 실패: " + Text.Left(res.Error ?? "?", 200));
            return null;
        }
        var data = res.Structured ?? new JsonObject();
        var en = Text.StrList(data["changelog_en"]); if (en.Count > 0) o.ChangelogEn = en;
        var ko = Text.StrList(data["changelog_ko"]); if (ko.Count > 0) o.ChangelogKo = ko;
        var reply = Text.Str(data, "reply_en"); if (!string.IsNullOrEmpty(reply)) o.ReplyEn = reply;
        var refs = Text.StrList(data["add_game_references"]);
        if (refs.Count > 0) ApplyGameReferences(mod, refs);
        return data;
    }

    static double NumOf(Dictionary<string, object?> d, string key, double def) =>
        d.TryGetValue(key, out var v) && v is long l ? l : v is double x ? x : def;

    void ApplyGameReferences(ModSpec mod, List<string> names)
    {
        var project = Path.Combine(a.ModDir(mod), mod.Project);
        var (newText, added) = Build.AddGameReferences(VersionEdit.ReadText(project), names, a.ManagedDir());
        if (added.Count == 0) return;
        File.WriteAllText(project, newText, new UTF8Encoding(false));
        Outcome(mod).Notes.Add("게임 어셈블리 참조 추가: " + string.Join(", ", added));
        if (!toolEdited.TryGetValue(mod.Id, out var set)) toolEdited[mod.Id] = set = new HashSet<string>();
        set.Add(mod.Project);
    }

    BuildResult FixUntilBuilds(ModSpec mod, BuildResult br, string template, Dictionary<string, object?> values0, int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            var values = new Dictionary<string, object?>(values0) { ["BUILD_ERRORS"] = br.ErrorText(), ["ATTEMPT"] = i + 1 };
            var data = ClaudeFix(mod, template, values, $"compile{i + 1}");
            br = a.BuildMod(mod, logFile);
            if (br.Ok) return br;
            var status = Text.Str(data, "status");
            if (data != null && status is "cannot_fix" or "needs_owner")
            {
                Outcome(mod).Notes.Add("Claude: " + Text.Left(Text.Str(data, "summary_ko") is { Length: > 0 } s ? s : Text.Str(data, "summary_en") ?? "", 300));
                break;
            }
        }
        return br;
    }

    SmokeResult RunSmoke(List<ModSpec> mods)
    {
        Stage("harness");
        var hb = a.BuildHarness(logFile);
        if (!hb.Ok) notes.Add("the test harness did not build: " + Text.Left(hb.ErrorText(5), 300));
        Stage("smoke test", string.Join(", ", mods.Select(m => m.Id)));
        var tester = a.NewSmokeTester();
        SmokeResult sm;
        try { sm = tester.Run(mods, claimed.Id, s => Stage("smoke test", s)); }
        finally { tester.RemoveHarness(); }
        File.WriteAllText(Path.Combine(work, $"smoke-{(long)Text.Now()}.txt"),
            sm.Summary() + "\n\n" + string.Join("\n\n", sm.Verdicts.Where(v => v.Errors.Count > 0).Select(v => string.Join("\n", v.Errors))), new UTF8Encoding(false));
        var gvText = Text.Str(sm.Harness, "game_version");
        if (!string.IsNullOrEmpty(gvText) && Versioning.ParseGameVersion(gvText) is { } gv) gameVersion = gv;
        smoke = sm;
        return sm;
    }

    PolicyResult CheckPolicy(ModSpec mod, int? maxLines = null)
    {
        var o = Outcome(mod);
        var g = a.Git(mod, logFile);
        var diff = g.DiffStaged(o.BaseCommit);
        var changes = Policy.ParseUnifiedDiff(diff);
        var toolPaths = toolEdited.TryGetValue(mod.Id, out var s) ? s : new HashSet<string>();
        var claudeChanges = changes.Where(c => !toolPaths.Contains(c.Path)).ToList();
        var cfg = PolicyConfig.FromDict(a.PolicyCfg);
        if (maxLines is int ml && ml > 0) cfg.MaxChangedLines = ml;
        var result = Policy.CheckDiff(claudeChanges, cfg, secrets: a.Cfg.Secrets());
        o.Changed = changes.Count > 0;
        o.Policy = result.Summary();
        o.PolicyOk = result.Ok;
        File.WriteAllText(Path.Combine(work, $"diff-{mod.Id}.patch"), diff, new UTF8Encoding(false));
        return result;
    }

    string BranchFor(ModSpec mod, string middle = "") => $"{a.Cfg.Str("git.branch_prefix", "cs2mmt/")}{middle}{claimed.Id}-{mod.Id}";

    void CommitRelease(ModSpec mod, string kindLabel, string subjectExtra = "")
    {
        var o = Outcome(mod);
        var rel = VersionEdit.PrepareRelease(a.ModDir(mod), mod, o.ChangelogEn, o.ChangelogKo, gameVersion);
        o.Release = new JsonObject
        {
            ["old_version"] = rel.OldVersion, ["new_version"] = rel.NewVersion,
            ["files"] = Text.StrArray(rel.FilesChanged), ["game_version_value"] = rel.GameVersionValue,
        };
        var br = a.BuildMod(mod, logFile); // the UI module header changed with the version
        if (!br.Ok) throw new JobFailedException($"{mod.Id} does not build after the version change: {br.ErrorText(5)}");
        var g = a.Git(mod, logFile);
        var branch = BranchFor(mod);
        g.NewBranch(branch);
        var lines = new List<string> { $"Version {rel.NewVersion}: {kindLabel}{subjectExtra}", "" };
        if (o.ChangelogEn.Count > 0) lines.AddRange(o.ChangelogEn.Select(l => "- " + Regex.Replace(l, @"^[-*]\s*", "")));
        else lines.Add("- Maintenance update.");
        lines.Add("");
        lines.Add($"Automated by CS2ModManagementTool (job {claimed.Id}).");
        if (installedBuild != null)
            lines.Add($"Tested in game on Steam build {installedBuild}{(gameVersion != null ? $" (game {gameVersion})" : "")}.");
        var co = a.Cfg.Str("git.co_author", "Claude <noreply@anthropic.com>");
        if (co != "" && o.ClaudeSessions.Any(s => Text.Truthy(s, "ok"))) { lines.Add(""); lines.Add("Co-Authored-By: " + co); }
        o.Commit = g.Commit(string.Join("\n", lines));
        o.Branch = branch;
        if (a.Cfg.Bool("git.push", true))
        {
            Stage("push branch", branch);
            g.Push(branch, setUpstream: true, forceWithLease: true);
        }
    }

    /// <summary>Uploads each mod (dependency order), then moves the default branch and tags it.</summary>
    bool PublishReady(List<ModSpec> mods, string verb = "NewVersion")
    {
        if (mods.Count == 0) return true;
        var procName = a.Cfg.Str("game.process_name", "Cities2.exe");
        if (Processes.IsRunning(procName))
        {
            Processes.Kill(procName);
            a.Sleep(10);
        }
        var exe = Publish.FindModPublisher(a.Cfg.Str("publish.modpublisher", ""), a.GameDir());
        if (exe == null)
        {
            foreach (var m in mods)
            {
                Outcome(m).Notes.Add("ModPublisher.exe를 찾지 못해 배포하지 못함");
                Outcome(m).Status = "failed";
            }
            return false;
        }
        bool allOk = true;
        var ids = mods.Select(m => m.Id).ToHashSet();
        foreach (var mod in a.Registry.BuildOrder(ids))
        {
            if (!ids.Contains(mod.Id)) continue;
            var o = Outcome(mod);
            var modDir = a.ModDir(mod);
            var info = PublishConfig.ReadInfo(VersionEdit.ReadText(Path.Combine(modDir, mod.PublishConfig)));
            var problems = PublishConfig.Validate(info, verb, modDir);
            if (problems.Count > 0)
            {
                o.Status = "failed"; o.Published = false;
                o.Notes.Add("배포 설정 문제: " + string.Join("; ", problems));
                allOk = false;
                continue;
            }
            var contentSrc = mod.ContentDir != "" ? Config.ExpandVars(mod.ContentDir) : Path.Combine(a.UserData, "Mods", mod.Assembly);
            Stage("publish", $"{mod.Id} {verb}");
            var staged = Publish.StageContent(contentSrc, Path.Combine(work, "publish", mod.Id));
            var res = Publish.RunModPublisher(exe, verb, Path.Combine(modDir, mod.PublishConfig), staged, a.Run,
                a.Cfg.Bool("publish.verbose", true), a.Cfg.Num("publish.timeout_minutes", 20) * 60, modDir, logFile);
            if (!res.Ok)
            {
                o.Published = false;
                o.Status = "failed";
                o.Notes.Add("업로드 실패: " + res.Message);
                allOk = false;
                if (res.Kind == "pdx_login")
                {
                    a.Clients.Notify($"Paradox 계정 로그인이 풀려 업로드하지 못했습니다. 휴가 때 PC에서 게임을 켜 로그인해 주세요. ({mod.DisplayName})", "error");
                    break;
                }
                continue;
            }
            o.Published = true;
            FinishGitAfterPublish(mod, verb);
        }
        return allOk;
    }

    void FinishGitAfterPublish(ModSpec mod, string verb)
    {
        var o = Outcome(mod);
        var g = a.Git(mod, logFile);
        if (!g.IsClean()) g.Commit($"PublishConfiguration after ModPublisher {verb}"); // ModPublisher may write back
        if (o.Branch != null) g.FastForward(mod.DefaultBranch, g.Head());
        var version = o.ReleaseValue("new_version");
        if (a.Cfg.Bool("git.push", true))
        {
            Stage("push", $"{mod.Id} {mod.DefaultBranch}");
            g.Push(mod.DefaultBranch);
            if (!string.IsNullOrEmpty(version) && verb == "NewVersion")
            {
                var tag = "v" + version;
                if (!g.TagsAt("HEAD").Contains(tag)) g.Tag(tag, $"{mod.DisplayName} {version}");
                g.PushTag(tag);
            }
        }
        o.Status = verb == "NewVersion" ? "released" : "metadata_updated";
    }

    string RequestApproval(List<ModSpec> mods, string kind, string title, string body)
    {
        var aid = $"ap-{DateTime.Now:MMdd}-{Text.HexToken(3)}";
        var entries = new JsonArray();
        foreach (var mod in mods)
        {
            var o = Outcome(mod);
            var slug = mod.GithubSlug;
            var compare = slug != null && o.Branch != null ? $"https://github.com/{slug}/compare/{mod.DefaultBranch}...{o.Branch}" : "";
            entries.Add(new JsonObject
            {
                ["id"] = mod.Id, ["branch"] = o.Branch, ["commit"] = o.Commit, ["version"] = o.ReleaseValue("new_version"),
                ["metadata_game_version"] = o.MetadataGameVersion, ["compare"] = compare,
            });
            if (compare != "") body += $"\n- {mod.DisplayName} 변경 보기: {compare}";
        }
        var pl = new JsonObject
        {
            ["mods"] = entries, ["source_job"] = claimed.Id, ["game_build"] = installedBuild,
            ["game_version"] = gameVersion?.ToString(), ["kind"] = kind,
        };
        var approval = Text.Str(payload, "approval") ?? "require";
        var sent = a.Clients.RequestApproval(new JsonObject
        {
            ["id"] = aid, ["job_id"] = claimed.Id, ["kind"] = kind, ["title"] = title, ["body"] = body,
            ["payload"] = pl, ["policy"] = approval,
        });
        if (sent == 0) throw new JobFailedException("could not reach any controller to ask for approval");
        foreach (var mod in mods) Outcome(mod).Status = "awaiting_approval";
        return aid;
    }

    // ------------------------------------------------------------------ job kinds

    string RunGameUpdate()
    {
        Stage("preflight");
        var problems = a.Preflight();
        if (problems.Count > 0) throw new JobFailedException(string.Join("; ", problems));
        var target = Text.Str(payload, "new_build");
        var old = Text.Str(payload, "old_build");
        var covered = a.State.GameUpdateCovered(target);
        if (covered != null && !Text.Truthy(payload, "manual"))
        {
            notes.Add("already handled by " + covered);
            return $"이미 처리된 업데이트입니다 ({covered}).";
        }
        // A game update without a known build (detected from the patch notes) waits longer for Steam.
        var st = EnsureSteamAndBuild(string.IsNullOrEmpty(target) ? null : target, string.IsNullOrEmpty(target) ? 600 : null);
        var mods = a.Registry.BuildOrder();
        Stage("sync");
        SyncMods(mods);
        var diffDir = ApiDiffDir(old, st.BuildId, mods);
        var template = a.Prompt("game_update_fix.md");
        var pn = Text.Arr(payload, "patch_notes").OfType<JsonObject>()
            .Select(n => $"## {Text.Py(Text.Str(n, "title"))}\n{Text.Left(Text.Str(n, "contents") ?? "", 6000)}").ToList();
        var baseValues = new Dictionary<string, object?>
        {
            ["OLD_BUILD"] = string.IsNullOrEmpty(old) ? "?" : old,
            ["NEW_BUILD"] = st.BuildId,
            ["GAME_VERSION"] = gameVersion?.ToString() ?? "unknown",
            ["API_DIFF"] = diffDir != null ? a.Rel(diffDir) + "/summary.md" : "(not available)",
            ["DECOMPILED_NEW"] = diffDir != null ? a.Rel(Path.Combine(a.CacheDir, "decompiled", st.BuildId)) : "(not available)",
            ["PATCH_NOTES"] = pn.Count > 0 ? string.Join("\n\n", pn) : "(no patch notes found)",
            ["JOB_ID"] = claimed.Id,
        };
        var failed = new HashSet<string>();
        int rounds = a.Cfg.Int("claude.compile_rounds", 2);
        foreach (var mod in mods)
        {
            var o = Outcome(mod);
            if (mod.DependsOn.Any(failed.Contains))
            {
                o.Status = "skipped";
                o.Notes.Add("의존 모드가 실패해 건너뜀");
                failed.Add(mod.Id);
                continue;
            }
            Stage("build", mod.Id);
            var br = a.BuildMod(mod, logFile);
            o.BuiltBefore = br.Ok;
            if (!br.Ok) br = FixUntilBuilds(mod, br, template, baseValues, rounds);
            o.BuildOk = br.Ok;
            if (!br.Ok)
            {
                o.Status = "failed";
                o.Notes.Add("빌드 실패: " + Text.Left(br.ErrorText(3), 300));
                failed.Add(mod.Id);
            }
        }
        var testable = mods.Where(m => Outcome(m).BuildOk).ToList();
        if (testable.Count > 0) SmokeAndFix(testable, baseValues);
        SettleAndRelease(mods, "game update", $" (game build {st.BuildId})");
        foreach (var mod in mods)
        {
            var o = Outcome(mod);
            if (o.BuildOk && o.SmokeOk == true) a.State.SetTested(mod.Id, st.BuildId, o.ReleaseValue("new_version") ?? "");
        }
        Decompile.Prune(a.CacheDir, a.Cfg.Int("decompile.keep_builds", 3));
        var head = $"게임 업데이트 대응: 빌드 {(string.IsNullOrEmpty(old) ? "?" : old)} → {st.BuildId}{(gameVersion != null ? $" (게임 {gameVersion})" : "")}";
        return head + "\n" + ModLines() + (notes.Count > 0 ? "\n" + string.Join("\n", notes.TakeLast(5)) : "");
    }

    void SmokeAndFix(List<ModSpec> testable, Dictionary<string, object?> baseValues)
    {
        var sm = RunSmoke(testable);
        bool requireCity = a.Cfg.Bool("game.require_city_load", true);
        int fixRounds = a.Cfg.Int("claude.smoke_rounds", 1);
        var template = a.Prompt("smoke_fix.md");
        for (int rnd = 0; rnd < fixRounds; rnd++)
        {
            if (!sm.CityLoaded) break;
            var failing = testable.Where(m => !sm.ModOk(m.Id)).ToList();
            if (failing.Count == 0) break;
            foreach (var mod in failing)
            {
                var v = sm.Verdict(mod.Id);
                var values = new Dictionary<string, object?>(baseValues)
                {
                    ["SMOKE_SUMMARY"] = v != null ? v.Summary() : "no verdict",
                };
                var errs = Text.Left(string.Join("\n\n", (v?.Errors ?? new List<string>()).Take(12)), 20000);
                values["SMOKE_ERRORS"] = errs != "" ? errs : "(no error lines; see the missing expectations)";
                var missing = v != null ? string.Join(", ", v.Missing) : "";
                values["MISSING"] = missing != "" ? missing : "(none)";
                ClaudeFix(mod, template, values, $"runtime{rnd + 1}");
                Outcome(mod).BuildOk = a.BuildMod(mod, logFile).Ok;
            }
            sm = RunSmoke(testable.Where(m => Outcome(m).BuildOk).ToList());
        }
        foreach (var mod in testable)
        {
            var o = Outcome(mod);
            if (!sm.CityLoaded)
            {
                o.SmokeOk = requireCity ? false : null;
                o.Notes.Add($"스모크 테스트에서 도시가 로드되지 않음 ({(sm.Note != "" ? sm.Note : "?")})");
                if (requireCity) o.Status = "failed";
            }
            else
            {
                o.SmokeOk = sm.ModOk(mod.Id);
                if (o.SmokeOk == false)
                {
                    o.Status = "failed";
                    var v = sm.Verdict(mod.Id);
                    o.Notes.Add("스모크 테스트 실패: " + (v != null ? v.Summary() : "?"));
                }
            }
        }
    }

    bool DeclaredOutside(ModSpec mod, out PublishInfo info)
    {
        info = PublishConfig.ReadInfo(VersionEdit.ReadText(Path.Combine(a.ModDir(mod), mod.PublishConfig)));
        return gameVersion != null && info.GameVersion != "" && !Versioning.WildcardMatches(info.GameVersion, gameVersion);
    }

    /// <summary>Policy gate, version bump, commit, then publish or ask for approval.</summary>
    void SettleAndRelease(List<ModSpec> mods, string kindLabel, string subjectExtra, int? maxLines = null)
    {
        var mode = Text.Str(payload, "approval") ?? "auto";
        var ready = new List<ModSpec>();
        var metadata = new List<ModSpec>();
        foreach (var mod in mods)
        {
            var o = Outcome(mod);
            if (o.Status is "failed" or "skipped" || !o.BuildOk || o.SmokeOk == false) continue;
            // Built against its dependency's DLL as it is on this PC: if that did not pass, hold it.
            var badDeps = mod.DependsOn.Where(d => Existing(d) is { Status: "failed" or "blocked" or "skipped" }).ToList();
            if (badDeps.Count > 0)
            {
                o.Status = "blocked";
                o.Notes.Add($"의존 모드 {string.Join(", ", badDeps)}가 통과하지 못해 보류");
                KeepForReview(mod);
                continue;
            }
            var res = CheckPolicy(mod, maxLines);
            if (!o.Changed)
            {
                o.Status = "ok_unchanged";
                if (DeclaredOutside(mod, out var inf) && inf.ModId != "") metadata.Add(mod);
                continue;
            }
            if (!res.Ok)
            {
                o.Status = "blocked";
                o.Notes.Add("정책 위반: " + string.Join("; ", res.Violations.Take(5)));
                KeepForReview(mod);
                continue;
            }
            if (!mod.Publish)
            {
                o.Status = "built";
                o.Notes.Add("배포 꺼짐(publish = false)");
                KeepForReview(mod);
                continue;
            }
            CommitRelease(mod, kindLabel, subjectExtra);
            var info = PublishConfig.ReadInfo(VersionEdit.ReadText(Path.Combine(a.ModDir(mod), mod.PublishConfig)));
            if (info.ModId == "")
            {
                o.Status = "built";
                o.Notes.Add("Paradox Mods에 아직 없는 모드라(ModId 없음) 배포 생략; 첫 등록은 직접 해야 함");
                continue;
            }
            ready.Add(mod);
        }
        // A mod released together with others (an API it offers changed) waits for its group.
        foreach (var mod in ready.ToList())
        {
            var blocked = a.Registry.ReleaseGroup(mod.Id).Where(g => g != mod.Id && Existing(g) is { Status: "failed" or "blocked" }).ToList();
            if (blocked.Count == 0) continue;
            ready.Remove(mod);
            Outcome(mod).Status = "blocked";
            Outcome(mod).Notes.Add($"함께 배포해야 하는 {string.Join(", ", blocked)} 실패로 보류");
        }
        foreach (var mod in metadata)
        {
            var o = Outcome(mod);
            var value = VersionEdit.UpdateGameVersionOnly(a.ModDir(mod), mod, gameVersion!);
            if (value == null) continue;
            o.MetadataGameVersion = value;
            var g = a.Git(mod, logFile);
            var branch = BranchFor(mod);
            g.NewBranch(branch);
            o.Commit = g.Commit($"GameVersion {value}: checked with game {gameVersion}\n\nAutomated by CS2ModManagementTool (job {claimed.Id}).");
            o.Branch = branch;
            o.Status = "metadata";
        }
        var metaOk = metadata.Where(m => Outcome(m).Status == "metadata").ToList();
        if (mode.Split(':')[0] == "auto")
        {
            if (ready.Count > 0) PublishReady(ready, "NewVersion");
            if (metaOk.Count > 0) PublishReady(metaOk, "Update");
            return;
        }
        var pending = ready.Concat(metaOk).ToList();
        if (pending.Count == 0) return;
        foreach (var m in metaOk)
            if (a.Cfg.Bool("git.push", true) && Outcome(m).Branch != null)
                a.Git(m, logFile).Push(Outcome(m).Branch!, setUpstream: true, forceWithLease: true);
        var lines = new List<string>();
        foreach (var m in pending)
        {
            var o = Outcome(m);
            if (o.Release != null)
                lines.Add($"- {m.DisplayName} {o.ReleaseValue("old_version")} → {o.ReleaseValue("new_version")}: {(o.ChangelogKo.Count > 0 ? string.Join("; ", o.ChangelogKo) : "-")}");
            else
                lines.Add($"- {m.DisplayName}: GameVersion {o.MetadataGameVersion}");
        }
        var title = $"{kindLabel} 배포 승인 요청 ({string.Join(", ", pending.Select(m => m.DisplayName))})";
        RequestApproval(pending, claimed.Kind, title, string.Join("\n", lines));
    }

    /// <summary>Pushes a change that will not ship to a review branch, then restores the default branch.</summary>
    void KeepForReview(ModSpec mod)
    {
        var o = Outcome(mod);
        var g = a.Git(mod, logFile);
        if (g.IsClean()) return;
        var branch = BranchFor(mod, "review-");
        g.NewBranch(branch);
        g.Commit($"Not published: needs the owner's review\n\n{o.Policy ?? ""}\n\nAutomated by CS2ModManagementTool (job {claimed.Id}).");
        if (a.Cfg.Bool("git.push", true))
        {
            try
            {
                g.Push(branch, setUpstream: true, forceWithLease: true);
                o.Notes.Add("검토용 브랜치 " + branch);
            }
            catch (GitException e) { o.Notes.Add("검토용 브랜치 푸시 실패: " + e.Message); }
        }
        g.Checkout(mod.DefaultBranch);
    }

    string RunBugfix()
    {
        var mod = a.Registry.Get(P("mod"));
        var reports = Text.Arr(payload, "reports").OfType<JsonObject>().ToList();
        string RepId(JsonObject r) => Text.Str(r["report"], "id") ?? "";
        var newIds = a.State.Unseen(reports.Select(RepId));
        if (newIds.Count == 0) return "이미 처리한 제보입니다.";
        reports = reports.Where(r => newIds.Contains(RepId(r))).ToList();
        Stage("preflight");
        var problems = a.Preflight();
        if (problems.Count > 0) throw new JobFailedException(string.Join("; ", problems));
        var st = EnsureSteamAndBuild(null);
        var group = a.Registry.BuildOrder(new[] { mod.Id }.Concat(a.Registry.DependentsOf(mod.Id)));
        Stage("sync");
        SyncMods(group);
        foreach (var m in group)
        {
            var br0 = a.BuildMod(m, logFile);
            Outcome(m).BuiltBefore = br0.Ok;
            Outcome(m).BuildOk = br0.Ok;
            if (!br0.Ok) throw new JobFailedException($"{m.Id} does not build as it is (a game update fix may be needed first): {br0.ErrorText(3)}");
        }
        var boundary = "REPORT-" + Text.HexToken(6);
        var blocks = new List<string>();
        foreach (var r in reports)
        {
            var rep = r["report"] as JsonObject ?? new JsonObject();
            var tri = r["triage"] as JsonObject ?? new JsonObject();
            var triOut = new JsonObject();
            foreach (var k in new[] { "kind", "summary_en", "repro_steps", "suspected_area", "game_version", "mod_version", "other_mods" })
                triOut[k] = tri[k]?.DeepClone();
            blocks.Add($"<<<{boundary} id={Text.Py(Text.Str(rep, "id"))} source={Text.Py(Text.Str(rep, "source"))} author={Text.Py(Text.Str(rep, "author"))} url={Text.Py(Text.Str(rep, "url"))}>>>\n" +
                $"{Text.Left(Text.Str(rep, "text") ?? "", 8000)}\n<<<END {boundary}>>>\nTriage: {Text.Json(triOut)}");
        }
        var values = new Dictionary<string, object?>
        {
            ["REPORTS"] = string.Join("\n\n", blocks),
            ["BOUNDARY"] = boundary,
            ["NEW_BUILD"] = st.BuildId,
            ["GAME_VERSION"] = gameVersion?.ToString() ?? "unknown",
            ["JOB_ID"] = claimed.Id,
        };
        int maxLines = (int)NumOf(a.PolicyCfg, "bugfix_max_changed_lines", 400);
        var data = ClaudeFix(mod, a.Prompt("bugfix.md"), values, "bugfix", maxLines);
        var o = Outcome(mod);
        string Reply() => o.ReplyEn != "" ? "\n답글 초안: " + Text.Left(o.ReplyEn, 800) : "";
        if (data == null || Text.Str(data, "status") != "fixed")
        {
            o.Status = "no_fix";
            var reason = Text.Str(data, "summary_ko") is { Length: > 0 } k ? k : Text.Str(data, "summary_en") is { Length: > 0 } e ? e : "Claude 세션 실패";
            o.Notes.Add(Text.Left(reason, 400));
            var g = a.Git(mod, logFile);
            if (!g.IsClean()) g.ResetHard(o.BaseCommit); // a half-done edit is not wanted
            a.State.MarkSeen(newIds);
            return $"버그 제보 검토 ({mod.DisplayName}): 자동 수정하지 않음\n{Text.Left(reason, 800)}{Reply()}";
        }
        var br = a.BuildMod(mod, logFile);
        if (!br.Ok) br = FixUntilBuilds(mod, br, a.Prompt("bugfix.md"), values, 1);
        o.BuildOk = br.Ok;
        if (!br.Ok)
        {
            o.Status = "failed";
            KeepForReview(mod);
            a.State.MarkSeen(newIds);
            return $"버그 수정 실패 ({mod.DisplayName}): 빌드되지 않음";
        }
        foreach (var dep in group.Where(d => d.Id != mod.Id))
        {
            var bd = a.BuildMod(dep, logFile);
            Outcome(dep).BuildOk = bd.Ok;
            if (bd.Ok) continue;
            o.Status = "failed";
            o.Notes.Add($"{dep.Id}가 이 수정으로 빌드되지 않음");
            KeepForReview(mod);
            a.State.MarkSeen(newIds);
            return $"버그 수정 실패 ({mod.DisplayName}): 의존 모드가 깨짐";
        }
        SmokeAndFix(group, values);
        foreach (var dep in group.Where(d => d.Id != mod.Id))
            if (Outcome(dep).Status != "failed") Outcome(dep).Status = "ok_unchanged";
        SettleAndRelease(new List<ModSpec> { mod }, "bug fix", "", maxLines);
        a.State.MarkSeen(newIds);
        return $"버그 수정 ({mod.DisplayName})\n{ModLines()}{Reply()}";
    }

    string RunPublishApproved()
    {
        var aid = P("approval_id");
        var state = a.Clients.ApprovalState(aid);
        if (state != "approved") throw new JobFailedException($"approval {aid} is {state}, not approved");
        var entries = Text.Arr(payload, "mods").OfType<JsonObject>().ToList();
        var mods = entries.Select(e => a.Registry.Get(Text.Str(e, "id") ?? "")).ToList();
        Stage("preflight");
        var st = EnsureSteamAndBuild(null);
        foreach (var e in entries)
        {
            var mod = a.Registry.Get(Text.Str(e, "id") ?? "");
            var o = Outcome(mod);
            var g = a.Git(mod, logFile);
            var branch = Text.Str(e, "branch") ?? "";
            var commit = Text.Str(e, "commit") ?? "";
            g.Fetch();
            var remote = g.Rev("origin/" + branch);
            if (remote != commit)
                throw new JobFailedException($"{mod.Id}: branch {branch} is at {Text.Left(remote, 10)}, but {Text.Left(commit, 10)} was approved; refusing to publish anything else");
            if (!g.IsAncestor("origin/" + mod.DefaultBranch, commit))
                throw new JobFailedException($"{mod.Id}: {mod.DefaultBranch} has moved on since the approval; the change needs a new run");
            g.Checkout(mod.DefaultBranch);
            g.Sync(mod.DefaultBranch);
            g.NewBranch(branch, commit);
            o.Branch = branch; o.Commit = commit;
            o.BaseCommit = g.Rev("origin/" + mod.DefaultBranch);
            var version = Text.Str(e, "version");
            o.Release = string.IsNullOrEmpty(version) ? null : new JsonObject { ["new_version"] = version };
            o.MetadataGameVersion = Text.Str(e, "metadata_game_version");
        }
        var ids = mods.Select(m => m.Id).ToHashSet();
        foreach (var mod in a.Registry.BuildOrder(ids))
        {
            var o = Outcome(mod);
            if (!ids.Contains(mod.Id)) a.Git(mod, logFile).Sync(mod.DefaultBranch); // a dependency not in the release
            var br = a.BuildMod(mod, logFile);
            o.BuildOk = br.Ok;
            if (!br.Ok) throw new JobFailedException($"{mod.Id} does not build at the approved commit: {br.ErrorText(3)}");
        }
        var approvedBuild = Text.Str(payload, "game_build");
        if (st.BuildId != approvedBuild)
        {
            notes.Add($"the game changed since the test (build {Text.Py(approvedBuild)} -> {st.BuildId}): testing again");
            // Smoke test without letting Claude change anything (the code was already approved).
            var sm = RunSmoke(mods);
            foreach (var mod in mods) Outcome(mod).SmokeOk = sm.CityLoaded ? sm.ModOk(mod.Id) : null;
            if (mods.Any(m => Outcome(m).SmokeOk == false))
                throw new JobFailedException("the approved change fails the smoke test on the current game build");
        }
        PublishReady(mods.Where(m => Outcome(m).Release != null).ToList(), "NewVersion");
        PublishReady(mods.Where(m => Outcome(m).Release == null).ToList(), "Update");
        return $"승인된 배포 ({aid})\n{ModLines()}";
    }

    /// <summary>Keeps Windows on for a remote session until !done or the time is up.</summary>
    string RunMaintenance()
    {
        // Lasts one start of the PC: after a restart it is over (the controller ends it too).
        if (claimed.Resumed) return "PC가 꺼졌다 켜져서 끝났습니다.";
        double hours = Math.Max(0, Text.Num(payload, "hours", 0)); // 0 = until !done
        double? end = hours > 0 ? Text.Now() + hours * 3600 : null;
        a.Clients.Notify("PC가 켜졌습니다. " + (end != null ? $"{hours.ToString("G", CultureInfo.InvariantCulture)}시간 뒤 꺼집니다." : "끌 때는 !done"));
        Power.PreventSleep();
        try
        {
            while (true)
            {
                if (end == null)
                {
                    Stage("maintenance", "!done 대기 중");
                    a.Sleep(60);
                    continue;
                }
                var left = end.Value - Text.Now();
                if (left <= 0) break;
                Stage("maintenance", $"남은 시간 {(int)(left / 60)}분");
                a.Sleep(Math.Min(60, left));
            }
        }
        catch (CancelledException) { return "PC를 끕니다 (!done)."; }
        finally { Power.AllowSleep(); }
        return "정한 시간이 지나 PC를 끕니다.";
    }

    string RunRehearsal()
    {
        var checks = new List<(string Name, bool Ok, string Detail)>();
        var problems = a.Preflight();
        checks.Add(("도구(dotnet, git, claude) 및 디스크", problems.Count == 0, string.Join("; ", problems)));
        Stage("claude ping");
        try
        {
            var tmp = Path.Combine(work, "ping");
            Directory.CreateDirectory(tmp);
            var res = a.Claude().Run(new ClaudeTask
            {
                Name = "cs2mmt-ping", Prompt = "Reply with {\"ok\": true} and nothing else.", Cwd = tmp, Schema = PingSchema(),
                DisallowedTools = new() { "Bash", "Edit", "Write", "WebFetch", "WebSearch", "PowerShell" },
                MaxTurns = 3, TimeoutS = 300, Model = a.Cfg.Str("claude.ping_model", "haiku"),
            });
            checks.Add(("Claude 인증", res.Ok, res.Error ?? ""));
        }
        catch (Exception e) { checks.Add(("Claude 인증", false, e.Message)); }
        AppStatus? st = null;
        try
        {
            st = EnsureSteamAndBuild(null);
            checks.Add(($"Steam·게임 상태 (빌드 {st.BuildId})", true, ""));
        }
        catch (CancelledException) { throw; }
        catch (Exception e) { checks.Add(("Steam·게임 상태", false, e.Message)); }
        var mods = a.Registry.BuildOrder();
        try
        {
            SyncMods(mods);
            checks.Add(("GitHub 동기화", true, ""));
        }
        catch (CancelledException) { throw; }
        catch (Exception e) { checks.Add(("GitHub 동기화", false, e.Message)); }
        foreach (var mod in mods)
        {
            var r = a.Run(new[] { "git", "-C", a.ModDir(mod), "push", "--dry-run", "origin", mod.DefaultBranch }, null, 120, null, logFile);
            checks.Add(($"GitHub 푸시 권한 ({mod.Id})", r.Ok, r.Ok ? "" : r.Tail(2)));
        }
        var built = new List<ModSpec>();
        foreach (var mod in mods)
        {
            BuildResult br;
            try { br = a.BuildMod(mod, logFile); }
            catch (Exception e) { checks.Add(($"빌드 {mod.Id}", false, e.Message)); continue; }
            Outcome(mod).BuildOk = br.Ok;
            checks.Add(($"빌드 {mod.Id}", br.Ok, br.Ok ? "" : br.ErrorText(2)));
            if (br.Ok) built.Add(mod);
        }
        if (built.Count > 0 && st != null)
        {
            var sm = RunSmoke(built);
            checks.Add(("스모크 테스트: 도시 로드", sm.CityLoaded, sm.Note));
            foreach (var mod in built)
                checks.Add(($"스모크 테스트 {mod.Id}", sm.ModOk(mod.Id), sm.Verdict(mod.Id)?.Summary() ?? ""));
        }
        try
        {
            var exe = Publish.FindModPublisher(a.Cfg.Str("publish.modpublisher", ""), a.GameDir());
            checks.Add(("ModPublisher 위치", exe != null, exe ?? "없음"));
        }
        catch (Exception e) { checks.Add(("ModPublisher 위치", false, e.Message)); }
        foreach (var mod in mods) Outcome(mod).Status = Outcome(mod).BuildOk ? "ok_unchanged" : "failed";
        var lines = new List<string> { "점검 리허설 결과 (배포 없음)" };
        foreach (var (name, ok, detail) in checks)
            lines.Add($"{(ok ? "✅" : "❌")} {name}{(detail != "" && !ok ? " — " + Text.Left(detail, 200) : "")}");
        notes.AddRange(checks.Where(c => !c.Ok).Select(c => $"{c.Name}: {c.Detail}"));
        // The rehearsal succeeded in finding problems; mark the job failed so it stands out.
        if (checks.Any(c => !c.Ok) && Existing("_rehearsal") == null) Outcome("_rehearsal").Status = "failed";
        return string.Join("\n", lines);
    }

    string RunTriage()
    {
        var items = Text.Arr(payload, "items").OfType<JsonObject>().ToList();
        var fresh = a.State.Unseen(items.Select(i => Text.Str(i, "id") ?? ""));
        items = items.Where(i => fresh.Contains(Text.Str(i, "id") ?? "")).ToList();
        if (items.Count == 0)
        {
            extraResult = new JsonObject { ["classified"] = new JsonArray() };
            return "";
        }
        Stage("triage", $"{items.Count} item(s)");
        var arr = new JsonArray(items.Select(i => (JsonNode?)i.DeepClone()).ToArray());
        var classified = Triage.Run(a.Claude(), a.Prompt("triage.md"), arr, a.Registry, Path.Combine(work, "triage.log"));
        bool Keep(string id) => classified.OfType<JsonObject>().Any(c => Text.Str(c, "id") == id && Text.Str(c, "kind") is "bug" or "crash" or "compatibility");
        a.State.MarkSeen(items.Select(i => Text.Str(i, "id") ?? "").Where(id => !Keep(id)));
        extraResult = new JsonObject { ["classified"] = classified };
        return "";
    }
}
