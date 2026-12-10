using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

/// <summary>Small helpers that keep the behaviour of the Python version this replaced.</summary>
public static class Text
{
    /// <summary>Compiles a regex written in Python syntax (named groups (?P&lt;n&gt;...), (?P=n)).</summary>
    public static Regex PyRegex(string pattern, RegexOptions options = RegexOptions.None)
    {
        var p = pattern.Replace("(?P<", "(?<");
        p = Regex.Replace(p, @"\(\?P=([A-Za-z_][A-Za-z0-9_]*)\)", @"\k<$1>");
        return new Regex(p, options | RegexOptions.CultureInvariant);
    }

    /// <summary>Python's fnmatch.fnmatchcase: '*' also matches '/', '[...]' classes, no case folding.</summary>
    public static bool FnMatch(string name, string pattern) => Regex.IsMatch(name, FnTranslate(pattern), RegexOptions.CultureInvariant | RegexOptions.Singleline);

    public static string FnTranslate(string pat)
    {
        var sb = new StringBuilder("^");
        int i = 0, n = pat.Length;
        while (i < n)
        {
            char c = pat[i++];
            if (c == '*') { while (i < n && pat[i] == '*') i++; sb.Append(".*"); }
            else if (c == '?') sb.Append('.');
            else if (c == '[')
            {
                int j = i;
                if (j < n && pat[j] == '!') j++;
                if (j < n && pat[j] == ']') j++;
                while (j < n && pat[j] != ']') j++;
                if (j >= n) sb.Append("\\[");
                else
                {
                    var stuff = pat.Substring(i, j - i).Replace("\\", "\\\\");
                    i = j + 1;
                    if (stuff.StartsWith('!')) stuff = "^" + stuff.Substring(1);
                    else if (stuff.StartsWith('^')) stuff = "\\" + stuff;
                    sb.Append('[').Append(stuff).Append(']');
                }
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.Append("\\z").ToString();
    }

    /// <summary>string.Template.safe_substitute: $name and ${name}; anything else is left alone.</summary>
    public static string RenderTemplate(string template, IReadOnlyDictionary<string, object?> values)
    {
        return Regex.Replace(template, @"\$(?:(?<esc>\$)|(?<named>[_a-zA-Z][_a-zA-Z0-9]*)|\{(?<braced>[_a-zA-Z][_a-zA-Z0-9]*)\})", m =>
        {
            if (m.Groups["esc"].Success) return "$";
            var name = m.Groups["named"].Success ? m.Groups["named"].Value : m.Groups["braced"].Value;
            return values.TryGetValue(name, out var v) ? Py(v) : m.Value;
        }, RegexOptions.CultureInvariant);
    }

    /// <summary>str(x) as Python prints it for the values the pipeline puts in prompts and messages.</summary>
    public static string Py(object? v) => v switch
    {
        null => "",
        string s => s,
        bool b => b ? "True" : "False",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        JsonNode j => j is JsonValue jv && jv.TryGetValue<string>(out var js) ? js : j.ToJsonString(),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    public static string Left(string? s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n);
    public static string Right(string? s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(s.Length - n);

    /// <summary>Python's str.splitlines() for \n and \r\n text.</summary>
    public static List<string> Lines(string text)
    {
        var parts = Regex.Split(text, "\r\n|\n|\r");
        var list = parts.ToList();
        if (list.Count > 0 && list[^1] == "") list.RemoveAt(list.Count - 1);
        return list;
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };
    public static readonly JsonSerializerOptions JsonIndented = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    public static string Json(JsonNode? n, bool indent = false) => n == null ? "null" : n.ToJsonString(indent ? JsonIndented : JsonOpts);

    // ---- reading loosely typed JSON (the job payloads) ----
    public static string? Str(JsonNode? n, string key)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        if (v == null) return null;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return s;
            return jv.ToJsonString();
        }
        return v.ToJsonString();
    }

    public static bool Truthy(JsonNode? n, string key)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        return Truthy(v);
    }

    public static bool Truthy(JsonNode? v)
    {
        if (v == null) return false;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (jv.TryGetValue<string>(out var s)) return s != "";
            if (jv.TryGetValue<double>(out var d)) return d != 0;
            return true;
        }
        if (v is JsonArray a) return a.Count > 0;
        if (v is JsonObject o) return o.Count > 0;
        return true;
    }

    public static double Num(JsonNode? n, string key, double def = 0)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var d)) return d;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return def;
    }

    public static JsonArray Arr(JsonNode? n, string key) =>
        n is JsonObject o && o.TryGetPropertyValue(key, out var x) && x is JsonArray a ? a : new JsonArray();

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();

    public static JsonArray StrArray(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var s in items) a.Add(s);
        return a;
    }

    public static List<string> StrList(JsonNode? n)
    {
        var o = new List<string>();
        if (n is JsonArray a) foreach (var x in a) if (x != null) o.Add(x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x.ToJsonString());
        return o;
    }

    public static string HexToken(int bytes)
    {
        var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
