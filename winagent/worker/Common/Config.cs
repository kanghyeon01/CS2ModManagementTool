using System.Globalization;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message) { }
}

/// <summary>
/// The agent's TOML config plus the secrets file it names (merged under [secrets]). Environment
/// variables CS2MMT__SECTION__KEY override single values.
/// </summary>
public sealed class Config
{
    public Dictionary<string, object?> Data { get; }
    public string? Path { get; }
    public string BaseDir { get; }

    public Config(Dictionary<string, object?> data, string? path)
    {
        Data = data;
        Path = path;
        BaseDir = path != null ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))! : Directory.GetCurrentDirectory();
    }

    public static Config Load(string path)
    {
        if (!File.Exists(path)) throw new ConfigException("config file not found: " + path);
        Dictionary<string, object?> data;
        try { data = Toml.Load(path); }
        catch (TomlException e) { throw new ConfigException(e.Message); }
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        string sp = data.TryGetValue("secrets_file", out var named) && named is string n && n != ""
            ? ResolvePath(n, dir)
            : System.IO.Path.Combine(dir, "secrets.toml");
        if (File.Exists(sp))
        {
            try { data = DeepMerge(data, Toml.Load(sp)); }
            catch (TomlException e) { throw new ConfigException(e.Message); }
        }
        data = DeepMerge(data, EnvOverrides());
        return new Config(data, path);
    }

    public static Dictionary<string, object?> DeepMerge(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        var o = new Dictionary<string, object?>(a);
        foreach (var (k, v) in b)
        {
            if (v is Dictionary<string, object?> vd && o.TryGetValue(k, out var cur) && cur is Dictionary<string, object?> cd)
                o[k] = DeepMerge(cd, vd);
            else
                o[k] = v;
        }
        return o;
    }

    static Dictionary<string, object?> EnvOverrides()
    {
        var o = new Dictionary<string, object?>();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var name = (string)e.Key;
            if (!name.StartsWith("CS2MMT__", StringComparison.Ordinal)) continue;
            var keys = name.Substring(8).Split("__", StringSplitOptions.RemoveEmptyEntries).Select(k => k.ToLowerInvariant()).ToList();
            if (keys.Count == 0) continue;
            var node = o;
            bool ok = true;
            foreach (var k in keys.Take(keys.Count - 1))
            {
                if (!node.TryGetValue(k, out var nxt)) { nxt = new Dictionary<string, object?>(); node[k] = nxt; }
                if (nxt is not Dictionary<string, object?> d) { ok = false; break; }
                node = d;
            }
            if (!ok) continue;
            object? value = e.Value as string;
            try { value = Toml.Parse("v = " + (string)e.Value!)["v"]; } catch (TomlException) { }
            node[keys[^1]] = value;
        }
        return o;
    }

    public object? Get(string dotted, object? def = null)
    {
        object? node = Data;
        foreach (var part in dotted.Split('.'))
        {
            if (node is not Dictionary<string, object?> d || !d.TryGetValue(part, out var nxt)) return def;
            node = nxt;
        }
        return node;
    }

    public string Str(string dotted, string def = "")
    {
        var v = Get(dotted);
        return v switch
        {
            null => def,
            string s => s,
            bool b => b ? "True" : "False",
            double d => d.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? def,
        };
    }

    public double Num(string dotted, double def)
    {
        var v = Get(dotted);
        return v switch
        {
            long l => l,
            double d => d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) => x,
            _ => def,
        };
    }

    public int Int(string dotted, int def) => (int)Num(dotted, def);

    public bool Bool(string dotted, bool def)
    {
        var v = Get(dotted);
        return v switch
        {
            null => def,
            bool b => b,
            long l => l != 0,
            string s => s != "" && !s.Equals("false", StringComparison.OrdinalIgnoreCase) && s != "0",
            _ => true,
        };
    }

    public Dictionary<string, object?> Section(string dotted)
    {
        var v = Get(dotted);
        if (v == null) return new Dictionary<string, object?>();
        if (v is Dictionary<string, object?> d) return d;
        throw new ConfigException($"'{dotted}' should be a table");
    }

    public string Require(string dotted)
    {
        var v = Str(dotted);
        if (v == "") throw new ConfigException($"missing setting '{dotted}'" + (Path != null ? " in " + Path : ""));
        return v;
    }

    public List<object?> List(string dotted, IEnumerable<object?>? def = null)
    {
        var v = Get(dotted);
        if (v == null) return def?.ToList() ?? new List<object?>();
        if (v is List<object?> l) return l;
        return new List<object?> { v };
    }

    public List<string> StrList(string dotted, IEnumerable<string>? def = null)
    {
        var v = Get(dotted);
        if (v == null) return def?.ToList() ?? new List<string>();
        if (v is List<object?> l) return l.Select(x => ToStr(x)).ToList();
        return new List<string> { ToStr(v) };
    }

    public static string ToStr(object? x) => x switch
    {
        null => "",
        string s => s,
        bool b => b ? "True" : "False",
        double d => d.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(x, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>A path setting, with ~ and %VARS% expanded, relative to the config file's folder.</summary>
    public string? GetPath(string dotted, string? def = null)
    {
        var v = Get(dotted, def);
        if (v is null || (v is string s0 && s0 == "")) return null;
        return ResolvePath(ToStr(v), BaseDir);
    }

    /// <summary>Every value under [secrets], for redaction in logs and the policy check.</summary>
    public List<string> Secrets()
    {
        var found = new List<string>();
        void Walk(object? n)
        {
            if (n is Dictionary<string, object?> d) foreach (var v in d.Values) Walk(v);
            else if (n is string s && s.Length >= 6) found.Add(s);
        }
        Walk(Get("secrets"));
        return found;
    }

    public static string ExpandVars(string value)
    {
        if (value.StartsWith('~'))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (value.Length == 1 || value[1] == '/' || value[1] == '\\') value = home + value.Substring(1);
        }
        value = Regex.Replace(value, @"%([^%]+)%", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value);
        value = Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}|\$([A-Za-z_][A-Za-z0-9_]*)", m =>
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return Environment.GetEnvironmentVariable(name) ?? m.Value;
        });
        return value;
    }

    public static string ResolvePath(string value, string baseDir)
    {
        var p = ExpandVars(value);
        if (!System.IO.Path.IsPathRooted(p)) p = System.IO.Path.Combine(baseDir, p);
        return System.IO.Path.GetFullPath(p);
    }
}
