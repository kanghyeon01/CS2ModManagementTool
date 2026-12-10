using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class TomlException : Exception
{
    public TomlException(string message) : base(message) { }
}

/// <summary>
/// A TOML reader for what the tool's config files use: tables, arrays of tables, dotted and
/// quoted keys, all four string kinds, integers, floats, booleans, arrays and inline tables.
/// Tables become Dictionary&lt;string, object?&gt;, arrays List&lt;object?&gt;, integers long.
/// </summary>
public static class Toml
{
    public static Dictionary<string, object?> Parse(string text) => new Parser(text).Parse();

    public static Dictionary<string, object?> Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);
        try { return Parse(text); }
        catch (TomlException e) { throw new TomlException(path + ": " + e.Message); }
    }

    static readonly Regex BareKey = new("[A-Za-z0-9_-]+", RegexOptions.CultureInvariant);
    static readonly Regex Number = new(
        @"[+-]?(?:0x[0-9A-Fa-f_]+|0o[0-7_]+|0b[01_]+|inf|nan|(?:\d[\d_]*)(?:\.\d[\d_]*)?(?:[eE][+-]?\d[\d_]*)?)",
        RegexOptions.CultureInvariant);

    sealed class Parser
    {
        readonly string s;
        int i;
        readonly Dictionary<string, object?> root = new();
        readonly HashSet<object> defined = new(ReferenceEqualityComparer.Instance);

        public Parser(string text) { s = text.Replace("\r\n", "\n"); }

        TomlException Error(string msg)
        {
            int line = 1, col = 1;
            for (int k = 0; k < i && k < s.Length; k++) { if (s[k] == '\n') { line++; col = 1; } else col++; }
            return new TomlException($"{msg} (line {line}, column {col})");
        }

        char Peek(int k = 0) => i + k < s.Length ? s[i + k] : '\0';
        bool StartsWith(string t, int at) => string.CompareOrdinal(s, at, t, 0, t.Length) == 0 && at + t.Length <= s.Length;

        void SkipWs() { while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++; }
        void SkipComment() { if (Peek() == '#') while (i < s.Length && s[i] != '\n') i++; }
        void SkipWsNlComments()
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n') i++;
                else if (c == '#') SkipComment();
                else break;
            }
        }
        void ExpectEol()
        {
            SkipWs(); SkipComment();
            if (i < s.Length)
            {
                if (s[i] != '\n') throw Error("expected the end of the line");
                i++;
            }
        }

        List<string> ParseKey()
        {
            var parts = new List<string>();
            while (true)
            {
                SkipWs();
                char c = Peek();
                if (c == '"') parts.Add(ParseBasicString());
                else if (c == '\'') parts.Add(ParseLiteralString());
                else
                {
                    var m = BareKey.Match(s, i);
                    if (!m.Success || m.Index != i) throw Error("invalid key");
                    parts.Add(m.Value);
                    i += m.Length;
                }
                SkipWs();
                if (Peek() == '.') { i++; continue; }
                return parts;
            }
        }

        string ParseBasicString()
        {
            if (StartsWith("\"\"\"", i)) return ParseMlBasic();
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw Error("unterminated string");
                char c = s[i];
                if (c == '"') { i++; return sb.ToString(); }
                if (c == '\n') throw Error("newline in a single-line string");
                if (c == '\\') { sb.Append(ParseEscape()); continue; }
                sb.Append(c); i++;
            }
        }

        string ParseEscape()
        {
            i++;
            char c = Peek();
            switch (c)
            {
                case 'b': i++; return "\b";
                case 't': i++; return "\t";
                case 'n': i++; return "\n";
                case 'f': i++; return "\f";
                case 'r': i++; return "\r";
                case '"': i++; return "\"";
                case '\\': i++; return "\\";
                case 'e': i++; return "\u001b";
                case 'u':
                case 'U':
                    int width = c == 'u' ? 4 : 8;
                    if (i + 1 + width > s.Length) throw Error("bad unicode escape");
                    var hex = s.Substring(i + 1, width);
                    if (!Regex.IsMatch(hex, "^[0-9A-Fa-f]+$")) throw Error("bad unicode escape");
                    i += 1 + width;
                    return char.ConvertFromUtf32(int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                default:
                    throw Error("bad escape \\" + c);
            }
        }

        string ParseMlBasic()
        {
            i += 3;
            if (Peek() == '\n') i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw Error("unterminated multi-line string");
                if (StartsWith("\"\"\"", i))
                {
                    int extra = 0;
                    while (extra < 2 && i + 3 + extra < s.Length && s[i + 3 + extra] == '"') extra++;
                    sb.Append('"', extra);
                    i += 3 + extra;
                    return sb.ToString();
                }
                char c = s[i];
                if (c == '\\')
                {
                    char nxt = Peek(1);
                    if (nxt == ' ' || nxt == '\t' || nxt == '\n')
                    {
                        int j = i + 1;
                        while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
                        if (j < s.Length && s[j] == '\n')
                        {
                            while (j < s.Length && (s[j] == ' ' || s[j] == '\t' || s[j] == '\n')) j++;
                            i = j;
                            continue;
                        }
                    }
                    sb.Append(ParseEscape());
                    continue;
                }
                sb.Append(c); i++;
            }
        }

        string ParseLiteralString()
        {
            if (StartsWith("'''", i))
            {
                i += 3;
                if (Peek() == '\n') i++;
                int end = s.IndexOf("'''", i, StringComparison.Ordinal);
                if (end < 0) throw Error("unterminated multi-line literal string");
                while (end + 3 < s.Length && s[end + 3] == '\'') end++;
                var text = s.Substring(i, end - i);
                i = end + 3;
                return text;
            }
            i++;
            int e = s.IndexOf('\'', i);
            int nl = s.IndexOf('\n', i);
            if (e < 0 || (nl >= 0 && nl < e)) throw Error("unterminated literal string");
            var t = s.Substring(i, e - i);
            i = e + 1;
            return t;
        }

        object? ParseValue()
        {
            SkipWs();
            char c = Peek();
            if (c == '"') return ParseBasicString();
            if (c == '\'') return ParseLiteralString();
            if (c == '[') return ParseArray();
            if (c == '{') return ParseInlineTable();
            if (StartsWith("true", i) && !IsBareAt(i + 4)) { i += 4; return true; }
            if (StartsWith("false", i) && !IsBareAt(i + 5)) { i += 5; return false; }
            var head = s.Substring(i, Math.Min(10, s.Length - i));
            if (Regex.IsMatch(head, @"^(\d{4}-\d{2}-\d{2}|\d{2}:\d{2})")) throw Error("dates and times are not supported by this reader");
            var m = Number.Match(s, i);
            if (!m.Success || m.Index != i || m.Length == 0) throw Error("invalid value");
            i += m.Length;
            return ParseNumber(m.Value);
        }

        bool IsBareAt(int at) => at < s.Length && (char.IsAsciiLetterOrDigit(s[at]) || s[at] == '_' || s[at] == '-');

        object ParseNumber(string text)
        {
            var t = text.Replace("_", "");
            long sign = t.StartsWith('-') ? -1 : 1;
            var body = t.TrimStart('+', '-');
            try
            {
                if (body.StartsWith("0x")) return sign * Convert.ToInt64(body.Substring(2), 16);
                if (body.StartsWith("0o")) return sign * Convert.ToInt64(body.Substring(2), 8);
                if (body.StartsWith("0b")) return sign * Convert.ToInt64(body.Substring(2), 2);
                if (body == "inf") return sign * double.PositiveInfinity;
                if (body == "nan") return double.NaN;
                if (Regex.IsMatch(body, @"^\d+$"))
                {
                    if (body.Length > 1 && body[0] == '0') throw Error("leading zeros are not allowed");
                    return sign * long.Parse(body, CultureInfo.InvariantCulture);
                }
                return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            catch (FormatException) { throw Error("invalid number " + text); }
            catch (OverflowException) { throw Error("invalid number " + text); }
        }

        List<object?> ParseArray()
        {
            i++;
            var list = new List<object?>();
            while (true)
            {
                SkipWsNlComments();
                if (Peek() == ']') { i++; return list; }
                list.Add(ParseValue());
                SkipWsNlComments();
                char c = Peek();
                if (c == ',') { i++; continue; }
                if (c == ']') { i++; return list; }
                throw Error("expected ',' or ']' in an array");
            }
        }

        Dictionary<string, object?> ParseInlineTable()
        {
            i++;
            var table = new Dictionary<string, object?>();
            SkipWs();
            if (Peek() == '}') { i++; return table; }
            while (true)
            {
                var key = ParseKey();
                SkipWs();
                if (Peek() != '=') throw Error("expected '=' in an inline table");
                i++;
                var value = ParseValue();
                Assign(table, key, value);
                SkipWs();
                char c = Peek();
                if (c == ',') { i++; continue; }
                if (c == '}') { i++; return table; }
                throw Error("expected ',' or '}' in an inline table");
            }
        }

        void Assign(Dictionary<string, object?> table, List<string> key, object? value)
        {
            var node = table;
            for (int k = 0; k < key.Count - 1; k++)
            {
                if (!node.TryGetValue(key[k], out var nxt)) { nxt = new Dictionary<string, object?>(); node[key[k]] = nxt; }
                if (nxt is not Dictionary<string, object?> d) throw Error("key " + string.Join(".", key) + " is already a value");
                node = d;
            }
            if (node.ContainsKey(key[^1])) throw Error("duplicate key " + string.Join(".", key));
            node[key[^1]] = value;
        }

        Dictionary<string, object?> TableAt(List<string> path, bool array)
        {
            object node = root;
            for (int idx = 0; idx < path.Count; idx++)
            {
                var part = path[idx];
                var dict = (Dictionary<string, object?>)node;
                bool last = idx == path.Count - 1;
                if (last && array)
                {
                    if (!dict.TryGetValue(part, out var arrObj)) { arrObj = new List<object?>(); dict[part] = arrObj; }
                    if (arrObj is not List<object?> arr) throw Error(string.Join(".", path) + " is not an array of tables");
                    var fresh = new Dictionary<string, object?>();
                    arr.Add(fresh);
                    return fresh;
                }
                if (!dict.TryGetValue(part, out var nxt) || nxt is null) { nxt = new Dictionary<string, object?>(); dict[part] = nxt; }
                if (nxt is List<object?> l)
                {
                    if (l.Count == 0 || l[^1] is not Dictionary<string, object?>) throw Error(string.Join(".", path.Take(idx + 1)) + " is not a table");
                    nxt = l[^1];
                }
                if (nxt is not Dictionary<string, object?>) throw Error(string.Join(".", path.Take(idx + 1)) + " is not a table");
                node = nxt!;
            }
            if (!defined.Add(node)) throw Error("table [" + string.Join(".", path) + "] defined twice");
            return (Dictionary<string, object?>)node;
        }

        public Dictionary<string, object?> Parse()
        {
            var current = root;
            while (true)
            {
                SkipWsNlComments();
                if (i >= s.Length) return root;
                if (StartsWith("[[", i))
                {
                    i += 2;
                    var path = ParseKey();
                    if (!StartsWith("]]", i)) throw Error("expected ']]'");
                    i += 2;
                    current = TableAt(path, true);
                    ExpectEol();
                    continue;
                }
                if (Peek() == '[')
                {
                    i++;
                    var path = ParseKey();
                    if (Peek() != ']') throw Error("expected ']'");
                    i++;
                    current = TableAt(path, false);
                    ExpectEol();
                    continue;
                }
                var key = ParseKey();
                SkipWs();
                if (Peek() != '=') throw Error("expected '='");
                i++;
                var value = ParseValue();
                Assign(current, key, value);
                ExpectEol();
            }
        }
    }
}
