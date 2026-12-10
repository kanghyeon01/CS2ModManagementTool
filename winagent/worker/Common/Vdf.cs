using System.Text;

namespace Cs2mmt.Common;

public sealed class VdfException : Exception
{
    public VdfException(string message) : base(message) { }
}

/// <summary>
/// Reader for Valve's text KeyValues format (appmanifest_*.acf, libraryfolders.vdf): quoted or
/// bare keys, each followed by a string or a { } block; // comments and [$WIN32] conditionals
/// are skipped; duplicate keys keep the last value.
/// </summary>
public static class Vdf
{
    public static Dictionary<string, object> Parse(string text)
    {
        var root = new Dictionary<string, object>();
        var stack = new List<Dictionary<string, object>> { root };
        string? pending = null;
        int i = 0, n = text.Length;
        while (i < n)
        {
            char c = text[i];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '﻿') { i++; continue; }
            if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                int j = text.IndexOf('\n', i);
                i = j < 0 ? n : j + 1;
                continue;
            }
            if (c == '{')
            {
                if (pending == null) throw new VdfException($"block without a key at offset {i}");
                var block = new Dictionary<string, object>();
                stack[^1][pending] = block;
                stack.Add(block);
                pending = null;
                i++;
                continue;
            }
            if (c == '}')
            {
                if (pending != null) throw new VdfException($"key '{pending}' without a value at offset {i}");
                if (stack.Count == 1) throw new VdfException($"unbalanced '}}' at offset {i}");
                stack.RemoveAt(stack.Count - 1);
                i++;
                continue;
            }
            if (c == '[')
            {
                int j = text.IndexOf(']', i);
                if (j < 0) throw new VdfException($"unterminated conditional at offset {i}");
                i = j + 1;
                continue;
            }
            string token;
            if (c == '"')
            {
                int start = i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (i >= n) throw new VdfException($"unterminated string starting at offset {start}");
                    char ch = text[i];
                    if (ch == '\\' && i + 1 < n && "nt\\\"".IndexOf(text[i + 1]) >= 0)
                    {
                        char e = text[i + 1];
                        sb.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e);
                        i += 2;
                        continue;
                    }
                    if (ch == '"') { i++; break; }
                    sb.Append(ch);
                    i++;
                }
                token = sb.ToString();
            }
            else
            {
                int start = i;
                while (i < n && " \t\r\n{}\"".IndexOf(text[i]) < 0) i++;
                token = text.Substring(start, i - start);
            }
            if (pending == null) pending = token;
            else
            {
                stack[^1][pending] = token;
                pending = null;
            }
        }
        if (pending != null) throw new VdfException($"key '{pending}' without a value at end of input");
        if (stack.Count != 1) throw new VdfException("missing '}' at end of input");
        return root;
    }

    /// <summary>Case-insensitive lookup (Steam is inconsistent about key case, e.g. 'StateFlags').</summary>
    public static object? GetCi(Dictionary<string, object>? d, string key)
    {
        if (d == null) return null;
        if (d.TryGetValue(key, out var v)) return v;
        foreach (var (k, val) in d) if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return val;
        return null;
    }
}
