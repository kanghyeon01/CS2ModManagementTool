using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class RegistryException : Exception
{
    public RegistryException(string message) : base(message) { }
}

/// <summary>A file that carries the mod version, e.g. the UI module header "* Version: 1.3.0".</summary>
public sealed record VersionLocation(string Path, string Pattern)
{
    public Regex Compiled()
    {
        var rx = Text.PyRegex(Pattern, RegexOptions.Multiline);
        if (!rx.GetGroupNames().Contains("v")) throw new RegistryException($"version pattern '{Pattern}' has no (?P<v>...) group");
        return rx;
    }
}

public sealed class ModSpec
{
    public string Id = "";
    public string DisplayName = "";
    public string Repo = "";
    public string Dir = "";
    public string Project = "";
    public string Assembly = "";
    public string PublishConfig = "Properties/PublishConfiguration.xml";
    public string DefaultBranch = "main";
    public List<string> DependsOn = new();
    public List<string> ReleaseWith = new();
    public List<string> ForumThreads = new();
    public bool GithubIssues = true;
    public List<string> Identifiers = new();
    public List<string> LogNames = new();
    public List<string> SmokeExpect = new();
    public List<VersionLocation> VersionFiles = new();
    public VersionLocation? ReadmeGameVersion;
    public bool Publish = true;
    public string ContentDir = "";
    public Dictionary<string, string> ExtraBuildProps = new();
    public List<string> TestMods = new();
    public List<string> OwnerNames = new();
    public string Notes = "";

    public string? GithubSlug
    {
        get
        {
            var m = Regex.Match(Repo.Trim(), @"^https?://github\.com/([^/]+)/([^/#?]+?)(?:\.git)?/?$");
            return m.Success ? m.Groups[1].Value + "/" + m.Groups[2].Value : null;
        }
    }

    public List<string> AllIdentifiers()
    {
        var ids = Identifiers.Count > 0 ? new List<string>(Identifiers) : new List<string> { Assembly };
        if (!ids.Contains(Assembly)) ids.Add(Assembly);
        return ids;
    }

    public List<string> AllLogNames() => LogNames.Count > 0 ? new List<string>(LogNames) : new List<string> { Assembly };
}

/// <summary>The mod registry (config/mods.toml): one [[mod]] table per mod, [defaults] for shared values.</summary>
public sealed class Registry
{
    public List<ModSpec> Mods { get; }
    public Dictionary<string, object?> Defaults { get; }

    public Registry(List<ModSpec> mods, Dictionary<string, object?> defaults) { Mods = mods; Defaults = defaults; }

    static readonly HashSet<string> KnownKeys = new()
    {
        "id", "display_name", "repo", "dir", "project", "assembly", "publish_config", "default_branch", "depends_on",
        "release_with", "forum_threads", "github_issues", "identifiers", "log_names", "smoke_expect", "version_files",
        "readme_game_version", "publish", "content_dir", "extra_build_props", "test_mods", "owner_names", "notes",
    };

    public ModSpec Get(string id) => Mods.FirstOrDefault(m => m.Id == id) ?? throw new KeyNotFoundException(id);
    public List<string> Ids() => Mods.Select(m => m.Id).ToList();

    /// <summary>Mods sorted so that every mod comes after the mods it depends on.</summary>
    public List<ModSpec> BuildOrder(IEnumerable<string>? only = null)
    {
        var onlyList = only?.ToList();
        var wanted = new HashSet<string>(onlyList != null && onlyList.Count > 0 ? onlyList : Ids());
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var m in Mods)
                if (wanted.Contains(m.Id))
                    foreach (var d in m.DependsOn)
                        if (wanted.Add(d)) changed = true;
        }
        var order = new List<ModSpec>();
        var state = new Dictionary<string, int>();
        void Visit(ModSpec mod, List<string> chain)
        {
            state.TryGetValue(mod.Id, out var s);
            if (s == 2) return;
            if (s == 1) throw new RegistryException("dependency cycle: " + string.Join(" -> ", chain.Append(mod.Id)));
            state[mod.Id] = 1;
            foreach (var dep in mod.DependsOn) Visit(Get(dep), chain.Append(mod.Id).ToList());
            state[mod.Id] = 2;
            if (wanted.Contains(mod.Id)) order.Add(mod);
        }
        foreach (var m in Mods) Visit(m, new List<string>());
        return order;
    }

    /// <summary>The mods that must be published together with modId (both directions).</summary>
    public List<string> ReleaseGroup(string modId)
    {
        var group = new HashSet<string> { modId };
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var m in Mods)
            {
                var linked = new HashSet<string>(m.ReleaseWith) { m.Id };
                if (linked.Overlaps(group) && !linked.IsSubsetOf(group))
                {
                    group.UnionWith(linked);
                    changed = true;
                }
            }
        }
        return BuildOrder(group.OrderBy(x => x, StringComparer.Ordinal)).Where(m => group.Contains(m.Id)).Select(m => m.Id).ToList();
    }

    public List<string> DependentsOf(string modId) => Mods.Where(m => m.DependsOn.Contains(modId)).Select(m => m.Id).ToList();

    static VersionLocation Location(object? raw, string where)
    {
        if (raw is not Dictionary<string, object?> d || !d.ContainsKey("path") || !d.ContainsKey("pattern"))
            throw new RegistryException(where + ": expected a table with 'path' and 'pattern'");
        var loc = new VersionLocation(Config.ToStr(d["path"]), Config.ToStr(d["pattern"]));
        loc.Compiled();
        return loc;
    }

    static List<string> StrList(object? v) => v switch
    {
        null => new List<string>(),
        string s => new List<string> { s },
        List<object?> l => l.Select(Config.ToStr).ToList(),
        _ => new List<string> { Config.ToStr(v) },
    };

    static ModSpec BuildMod(Dictionary<string, object?> raw, Dictionary<string, object?> defaults, int index)
    {
        var merged = new Dictionary<string, object?>();
        foreach (var (k, v) in defaults) if (KnownKeys.Contains(k)) merged[k] = v;
        foreach (var (k, v) in raw) merged[k] = v;
        var unknown = raw.Keys.Where(k => !KnownKeys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0) throw new RegistryException($"mod #{index + 1}: unknown keys {string.Join(", ", unknown)}");
        foreach (var key in new[] { "id", "repo", "project", "assembly" })
            if (!merged.TryGetValue(key, out var v) || v is null || (v is string s && s == ""))
                throw new RegistryException($"mod #{index + 1}: '{key}' is required");
        var id = Config.ToStr(merged["id"]);
        if (!Regex.IsMatch(id, "^[A-Za-z0-9_.-]+$")) throw new RegistryException($"mod id '{id}': use letters, digits, '.', '_' or '-'");
        string Get(string k, string def) => merged.TryGetValue(k, out var v) && v != null ? Config.ToStr(v) : def;
        bool GetB(string k, bool def) => merged.TryGetValue(k, out var v) && v is bool b ? b : def;
        var m = new ModSpec
        {
            Id = id,
            DisplayName = Get("display_name", id),
            Repo = Get("repo", ""),
            Dir = Get("dir", "mods/" + id),
            Project = Get("project", ""),
            Assembly = Get("assembly", ""),
            PublishConfig = Get("publish_config", "Properties/PublishConfiguration.xml"),
            DefaultBranch = Get("default_branch", "main"),
            DependsOn = StrList(merged.GetValueOrDefault("depends_on")),
            ReleaseWith = StrList(merged.GetValueOrDefault("release_with")),
            ForumThreads = StrList(merged.GetValueOrDefault("forum_threads")),
            GithubIssues = GetB("github_issues", true),
            Identifiers = StrList(merged.GetValueOrDefault("identifiers")),
            LogNames = StrList(merged.GetValueOrDefault("log_names")),
            SmokeExpect = StrList(merged.GetValueOrDefault("smoke_expect")),
            Publish = GetB("publish", true),
            ContentDir = Get("content_dir", ""),
            TestMods = StrList(merged.GetValueOrDefault("test_mods")),
            OwnerNames = StrList(merged.GetValueOrDefault("owner_names")),
            Notes = Get("notes", ""),
        };
        if (merged.GetValueOrDefault("version_files") is List<object?> vf)
            m.VersionFiles = vf.Select(x => Location(x, id + ".version_files")).ToList();
        var rgv = merged.GetValueOrDefault("readme_game_version");
        if (rgv is Dictionary<string, object?> rd && rd.Count > 0) m.ReadmeGameVersion = Location(rgv, id + ".readme_game_version");
        foreach (var rx in m.SmokeExpect) Text.PyRegex(rx);
        if (merged.GetValueOrDefault("extra_build_props") is Dictionary<string, object?> props)
            m.ExtraBuildProps = props.ToDictionary(kv => kv.Key, kv => Config.ToStr(kv.Value));
        return m;
    }

    public static Registry Load(string path)
    {
        var data = Toml.Load(path);
        var defaults = data.GetValueOrDefault("defaults") as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        if (data.GetValueOrDefault("mod") is not List<object?> raws || raws.Count == 0) throw new RegistryException(path + ": no [[mod]] entries");
        var mods = raws.Select((r, i) => BuildMod((Dictionary<string, object?>)r!, defaults, i)).ToList();
        var seen = new HashSet<string>();
        foreach (var m in mods)
            if (!seen.Add(m.Id)) throw new RegistryException($"duplicate mod id '{m.Id}'");
        var reg = new Registry(mods, defaults);
        foreach (var m in mods)
            foreach (var d in m.DependsOn.Concat(m.ReleaseWith))
                if (!seen.Contains(d)) throw new RegistryException($"mod {m.Id} refers to unknown mod '{d}'");
        reg.BuildOrder();
        return reg;
    }
}
