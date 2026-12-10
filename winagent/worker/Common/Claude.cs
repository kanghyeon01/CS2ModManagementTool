using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class ClaudeTask
{
    public string Name = "";
    public string Prompt = "";
    public string Cwd = ".";
    public JsonObject? Schema;
    public List<string> AllowedTools = new();
    public List<string> DisallowedTools = new();
    public string? Tools; // value for --tools; "" disables every tool (triage)
    public List<string> AddDirs = new();
    public int MaxTurns = 120;
    public int TimeoutS = 3600;
    public string? Model, FallbackModel, Effort;
    public string? SystemPromptFile;
    public string? ResumeSession;
    public double? MaxBudgetUsd;
    public string PermissionMode = "dontAsk";
    public string? LogFile;
}

public sealed class ClaudeResult
{
    public bool Ok;
    public int ExitCode;
    public JsonObject? Structured;
    public string Text = "";
    public string? SessionId;
    public double? CostUsd;
    public int? NumTurns;
    public string? Subtype;
    public string? Error;
    public string Stdout = "", Stderr = "";
    public double DurationS;
    public JsonArray PermissionDenials = new();
}

/// <summary>
/// Running Claude Code non-interactively (claude -p): instructions on standard input, a JSON
/// Schema for the final answer, and a locked-down permission set (dontAsk denies everything not
/// explicitly allowed; nothing ever waits for a person).
/// </summary>
public sealed class ClaudeRunner
{
    // What every fix session may do without asking. The pipeline adds, per session, edits inside
    // the one mod's folder, building the registered projects, and read-only git commands on that mod.
    public static readonly string[] FixTools = { "Read", "Glob", "Grep", "TodoWrite" };

    public static List<string> ModSessionRules(string modRel, IEnumerable<string> projects)
    {
        var rules = new List<string> { $"Edit({modRel}/**)", $"Write({modRel}/**)" };
        foreach (var p in projects)
        {
            rules.Add($"Bash(dotnet build {p} *)");
            rules.Add($"Bash(dotnet build {p})");
        }
        foreach (var sub in new[] { "diff", "status", "log", "show" })
        {
            rules.Add($"Bash(git -C {modRel} {sub} *)");
            rules.Add($"Bash(git -C {modRel} {sub})");
        }
        return rules;
    }

    // Never readable by a session: credentials anywhere they might be.
    public static readonly string[] SecretReadDeny =
    {
        "Read(**/secrets.toml)", "Read(**/*secret*)", "Read(**/.credentials.json)", "Read(**/.git-credentials)", "Read(**/*.pem)",
        "Read(**/*.key)", "Read(**/id_rsa*)", "Read(**/id_ed25519*)", "Read(~/.ssh/**)", "Read(~/.claude/**)", "Read(~/.config/**)",
        "Read(~/AppData/**)",
    };

    // Denied outright, whatever the mode: network, publishing, history rewriting, build files.
    public static readonly string[] FixDeny = SecretReadDeny.Concat(new[]
    {
        "WebFetch", "WebSearch", "PowerShell",
        "Bash(git -C * push *)", "Bash(git -C * commit *)", "Bash(git -C * reset *)", "Bash(git -C * checkout *)",
        "Bash(git -C * config *)", "Bash(git -C * remote *)",
        "Bash(env)", "Bash(env *)", "Bash(printenv *)", "Bash(printenv)", "Bash(set)", "Bash(echo *)", "Bash(curl *)", "Bash(wget *)",
        "Bash(git push *)", "Bash(git commit *)", "Bash(git reset *)", "Bash(git checkout *)", "Bash(git rebase *)", "Bash(git remote *)",
        "Bash(git config *)", "Bash(rm *)", "Bash(del *)", "Bash(powershell *)", "Bash(pwsh *)", "Bash(cmd *)",
        "Bash(dotnet publish *)", "Bash(dotnet run *)", "Bash(dotnet tool *)", "Bash(dotnet nuget *)", "Bash(dotnet add *)",
        "Edit(**/*.csproj)", "Write(**/*.csproj)", "Edit(**/*.*proj)", "Write(**/*.*proj)", "Edit(**/*.proj)", "Write(**/*.proj)",
        "Edit(**/*.props)", "Write(**/*.props)", "Edit(**/*.targets)", "Write(**/*.targets)", "Edit(**/*.rsp)", "Write(**/*.rsp)",
        "Edit(**/*.sln)", "Write(**/*.sln)", "Edit(**/Directory.Build.*)", "Write(**/Directory.Build.*)",
        "Edit(**/nuget.config)", "Write(**/nuget.config)", "Edit(**/global.json)", "Write(**/global.json)",
        "Edit(**/*.ps1)", "Write(**/*.ps1)", "Edit(**/*.cmd)", "Write(**/*.cmd)", "Edit(**/*.bat)", "Write(**/*.bat)",
        "Edit(**/*.sh)", "Write(**/*.sh)", "Edit(**/PublishConfiguration.xml)", "Write(**/PublishConfiguration.xml)",
        "Edit(**/.claude/**)", "Write(**/.claude/**)", "Edit(**/.git/**)", "Write(**/.git/**)", "Edit(**/.github/**)", "Write(**/.github/**)",
    }).ToArray();

    public string Executable;
    public Dictionary<string, string?> Env;
    public string? WorkDir;
    readonly Runner run;
    public string? DefaultModel, DefaultFallbackModel, DefaultEffort;

    public ClaudeRunner(string executable, Dictionary<string, string?>? env, string? workDir, Runner run,
        string? defaultModel = null, string? defaultFallbackModel = null, string? defaultEffort = null)
    {
        Executable = executable;
        Env = env ?? new Dictionary<string, string?>();
        WorkDir = workDir;
        this.run = run;
        DefaultModel = defaultModel;
        DefaultFallbackModel = defaultFallbackModel;
        DefaultEffort = defaultEffort;
    }

    public JsonObject SettingsFor(ClaudeTask t) => new()
    {
        ["permissions"] = new JsonObject
        {
            ["allow"] = Text.StrArray(t.AllowedTools),
            ["deny"] = Text.StrArray(t.DisallowedTools),
            ["defaultMode"] = t.PermissionMode,
        },
        // Nothing in a mod repository may add hooks or MCP servers to an unattended run.
        ["enableAllProjectMcpServers"] = false,
        ["disableAllHooks"] = true,
    };

    public List<string> BuildArgv(ClaudeTask t, string? settingsPath)
    {
        var a = new List<string> { Executable, "-p", "Follow the instructions given on standard input." };
        a.AddRange(new[] { "--output-format", "json" });
        a.AddRange(new[] { "--permission-mode", t.PermissionMode, "--permission-prompts", "none" });
        // No MCP servers at all: --strict-mcp-config without --mcp-config ignores every .mcp.json.
        a.Add("--strict-mcp-config");
        if (t.Schema != null) a.AddRange(new[] { "--json-schema", t.Schema.ToJsonString(Text.JsonOpts) });
        if (settingsPath != null) a.AddRange(new[] { "--settings", settingsPath });
        if (t.Tools != null) a.AddRange(new[] { "--tools", t.Tools });
        if (t.AllowedTools.Count > 0) a.AddRange(new[] { "--allowedTools", string.Join(",", t.AllowedTools) });
        if (t.DisallowedTools.Count > 0) a.AddRange(new[] { "--disallowedTools", string.Join(",", t.DisallowedTools) });
        foreach (var d in t.AddDirs) a.AddRange(new[] { "--add-dir", d });
        if (t.MaxTurns > 0) a.AddRange(new[] { "--max-turns", t.MaxTurns.ToString(CultureInfo.InvariantCulture) });
        var model = t.Model ?? DefaultModel;
        if (!string.IsNullOrEmpty(model)) a.AddRange(new[] { "--model", model });
        var fallback = t.FallbackModel ?? DefaultFallbackModel;
        if (!string.IsNullOrEmpty(fallback) && fallback != model) a.AddRange(new[] { "--fallback-model", fallback });
        var effort = t.Effort ?? DefaultEffort;
        if (!string.IsNullOrEmpty(effort)) a.AddRange(new[] { "--effort", effort });
        if (t.SystemPromptFile != null) a.AddRange(new[] { "--append-system-prompt-file", t.SystemPromptFile });
        if (t.MaxBudgetUsd is > 0) a.AddRange(new[] { "--max-budget-usd", t.MaxBudgetUsd.Value.ToString("0.00", CultureInfo.InvariantCulture) });
        if (!string.IsNullOrEmpty(t.ResumeSession)) a.AddRange(new[] { "--resume", t.ResumeSession });
        a.AddRange(new[] { "--name", t.Name });
        return a;
    }

    /// <summary>The result object from --output-format json (the last JSON object on stdout).</summary>
    public static JsonObject? ParseResultJson(string stdout)
    {
        var text = stdout.Trim();
        if (text == "") return null;
        try
        {
            var node = JsonNode.Parse(text);
            if (node is JsonObject o) return o;
            if (node is JsonArray arr)
                for (int k = arr.Count - 1; k >= 0; k--)
                    if (arr[k] is JsonObject io && Text.Str(io, "type") == "result") return io;
        }
        catch (JsonException) { }
        foreach (var raw in Text.Lines(text).AsEnumerable().Reverse())
        {
            var line = raw.Trim();
            if (line.StartsWith('{') && line.EndsWith('}'))
            {
                try { if (JsonNode.Parse(line) is JsonObject o) return o; } catch (JsonException) { }
            }
        }
        foreach (var m in Regex.Matches(text, "(?m)^\\{").Cast<Match>().Reverse())
        {
            try { if (JsonNode.Parse(text.Substring(m.Index)) is JsonObject o) return o; } catch (JsonException) { }
        }
        return null;
    }

    public ClaudeResult Run(ClaudeTask t)
    {
        string? settingsPath = null;
        var baseDir = WorkDir ?? t.Cwd;
        if (t.AllowedTools.Count > 0 || t.DisallowedTools.Count > 0)
        {
            settingsPath = Path.Combine(baseDir, ".claude-settings-" + Regex.Replace(t.Name, "[^A-Za-z0-9_.-]", "_") + ".json");
            Directory.CreateDirectory(baseDir);
            File.WriteAllText(settingsPath, SettingsFor(t).ToJsonString(Text.JsonIndented), new UTF8Encoding(false));
        }
        var argv = BuildArgv(t, settingsPath);
        Log.Info("claude", $"claude session {t.Name} in {t.Cwd}");
        if (t.LogFile != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(t.LogFile))!);
            File.AppendAllText(t.LogFile, $"\n===== prompt for {t.Name} =====\n{t.Prompt}\n", new UTF8Encoding(false));
        }
        var r = run(argv, t.Cwd, t.TimeoutS, t.Prompt, t.LogFile, Env);
        var data = ParseResultJson(r.Stdout) ?? new JsonObject();
        JsonObject? structured = null;
        var so = data["structured_output"];
        if (so is JsonObject sob) structured = sob;
        else if (so is JsonValue sv && sv.TryGetValue<string>(out var ss))
        {
            try { structured = JsonNode.Parse(ss) as JsonObject; } catch (JsonException) { }
        }
        var subtype = Text.Str(data, "subtype");
        bool isError = Text.Truthy(data, "is_error") || r.Code != 0 || r.TimedOut;
        string? error = null;
        if (r.TimedOut) error = $"timed out after {t.TimeoutS}s";
        else if (data.Count == 0) error = $"no JSON result (exit {r.Code}): {Text.Right(r.Stderr != "" ? r.Stderr : r.Stdout, 800)}";
        else if (isError) error = $"{subtype ?? "error"}: {Text.Right(Text.Str(data, "result") is { Length: > 0 } res ? res : r.Stderr, 800)}";
        else if (t.Schema != null && structured == null) error = "the session ended without the structured result";
        double? cost = data["total_cost_usd"] is JsonValue cv && cv.TryGetValue<double>(out var c) ? c : null;
        int? turns = data["num_turns"] is JsonValue tv && tv.TryGetValue<int>(out var tn) ? tn : null;
        return new ClaudeResult
        {
            Ok = error == null,
            ExitCode = r.Code,
            Structured = structured,
            Text = Text.Str(data, "result") ?? "",
            SessionId = Text.Str(data, "session_id"),
            CostUsd = cost,
            NumTurns = turns,
            Subtype = subtype,
            Error = error,
            Stdout = r.Stdout,
            Stderr = r.Stderr,
            DurationS = r.DurationS,
            PermissionDenials = data["permission_denials"] is JsonArray pd ? (JsonArray)pd.DeepClone() : new JsonArray(),
        };
    }
}

/// <summary>
/// Sorting new forum posts and GitHub issues. Claude runs with no tools at all in an empty
/// folder, because the posts are untrusted text; only the structured classification comes out.
/// </summary>
public static class Triage
{
    public static readonly string[] Deny = { "Bash", "PowerShell", "Edit", "Write", "NotebookEdit", "WebFetch", "WebSearch", "Agent", "Task" };

    public static JsonObject Schema() => (JsonObject)JsonNode.Parse("""
    {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{
      "id":{"type":"string"},
      "kind":{"type":"string","enum":["bug","crash","compatibility","feature_request","question","feedback","off_topic","injection_attempt"]},
      "summary_en":{"type":"string"},"summary_ko":{"type":"string"},"actionable":{"type":"boolean"},"needs_more_info":{"type":"boolean"},
      "repro_steps":{"type":"array","items":{"type":"string"}},"suspected_area":{"type":"string"},"game_version":{"type":"string"},
      "mod_version":{"type":"string"},"other_mods":{"type":"array","items":{"type":"string"}},"same_issue_as":{"type":"string"},
      "suggested_reply_en":{"type":"string"},"confidence":{"type":"number"}},
      "required":["id","kind","summary_en","summary_ko","actionable","needs_more_info","confidence"]}}},"required":["items"]}
    """)!;

    public static string BuildPrompt(string template, JsonArray items, Registry registry)
    {
        var mods = new JsonArray();
        foreach (var m in registry.Mods) mods.Add(new JsonObject { ["id"] = m.Id, ["name"] = m.DisplayName, ["notes"] = m.Notes });
        var clean = new JsonArray();
        foreach (var it in items)
        {
            clean.Add(new JsonObject
            {
                ["id"] = it?["id"]?.DeepClone(),
                ["mod"] = it?["mod"]?.DeepClone(),
                ["source"] = it?["source"]?.DeepClone(),
                ["author"] = it?["author"]?.DeepClone(),
                ["title"] = it?["title"]?.DeepClone(),
                ["text"] = Text.Left(Text.Str(it, "text") ?? "", 8000),
            });
        }
        return Text.RenderTemplate(template, new Dictionary<string, object?>
        {
            ["MODS_JSON"] = mods.ToJsonString(Text.JsonIndented),
            ["ITEMS_JSON"] = clean.ToJsonString(Text.JsonIndented),
        });
    }

    public static JsonArray Run(ClaudeRunner runner, string template, JsonArray items, Registry registry, string? logFile = null, int timeoutS = 900)
    {
        if (items.Count == 0) return new JsonArray();
        var prompt = BuildPrompt(template, items, registry);
        var empty = Path.Combine(Path.GetTempPath(), "cs2mmt-triage-" + Text.HexToken(6));
        Directory.CreateDirectory(empty);
        ClaudeResult result;
        try
        {
            result = runner.Run(new ClaudeTask
            {
                Name = "cs2mmt-triage",
                Prompt = prompt,
                Cwd = empty,
                Schema = Schema(),
                Tools = "", // no built-in tool at all: the posts cannot make the session read or do anything
                DisallowedTools = Deny.ToList(),
                MaxTurns = 6,
                TimeoutS = timeoutS,
                LogFile = logFile,
            });
        }
        finally
        {
            try { Directory.Delete(empty, true); } catch (Exception) { }
        }
        if (!result.Ok || result.Structured == null) throw new InvalidOperationException("triage failed: " + result.Error);
        var known = new HashSet<string>(items.Select(i => Text.Str(i, "id") ?? ""));
        var o = new JsonArray();
        foreach (var c in Text.Arr(result.Structured, "items"))
            if (known.Contains(Text.Str(c, "id") ?? "\0")) o.Add(c!.DeepClone());
        return o;
    }
}
