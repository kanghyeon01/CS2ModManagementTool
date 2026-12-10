using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed record Diagnostic(string Kind, string Code, string Message, string File = "", int Line = 0, int Column = 0)
{
    public string Short()
    {
        var where = "";
        if (File != "") where = Line != 0 ? $"{File}({Line},{Column}): " : File + ": ";
        return $"{where}{Kind} {Code}: {Message}";
    }
}

/// <summary>Parsing MSBuild / C# compiler output into a short list of diagnostics.</summary>
public static class BuildLog
{
    static readonly Regex WithLocation = new(
        @"^\s*(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?(?:,\d+,\d+)?\)\s*:\s*(?<kind>error|warning)\s*(?<code>[A-Z]{2,}\d+)?\s*:\s*(?<msg>.*?)\s*(?:\[(?<proj>[^\]]+)\])?\s*$",
        RegexOptions.CultureInvariant);
    static readonly Regex WithoutLocation = new(
        @"^\s*(?:(?<file>[^:\[]+?)\s*:\s*)?(?<kind>error|warning)\s+(?<code>[A-Z]{2,}\d+)\s*:\s*(?<msg>.*?)\s*(?:\[(?<proj>[^\]]+)\])?\s*$",
        RegexOptions.CultureInvariant);

    public static List<Diagnostic> Parse(string output)
    {
        var seen = new HashSet<Diagnostic>();
        var o = new List<Diagnostic>();
        foreach (var raw in Text.Lines(output))
        {
            var line = raw.TrimEnd();
            Diagnostic d;
            var m = WithLocation.Match(line);
            if (m.Success)
            {
                d = new Diagnostic(m.Groups["kind"].Value, m.Groups["code"].Success ? m.Groups["code"].Value : "", m.Groups["msg"].Value.Trim(),
                    m.Groups["file"].Value.Trim(), int.Parse(m.Groups["line"].Value), m.Groups["col"].Success ? int.Parse(m.Groups["col"].Value) : 0);
            }
            else
            {
                m = WithoutLocation.Match(line);
                if (!m.Success) continue;
                d = new Diagnostic(m.Groups["kind"].Value, m.Groups["code"].Value, m.Groups["msg"].Value.Trim(),
                    m.Groups["file"].Success ? m.Groups["file"].Value.Trim() : "");
            }
            if (!seen.Add(d)) continue; // MSBuild repeats every diagnostic in its summary
            o.Add(d);
        }
        return o;
    }

    public static string Format(List<Diagnostic> diags, int limit = 60, string kind = "error")
    {
        var selected = diags.Where(d => d.Kind == kind).ToList();
        var lines = selected.Take(limit).Select(d => d.Short()).ToList();
        if (selected.Count > limit) lines.Add($"... and {selected.Count - limit} more");
        return string.Join("\n", lines);
    }
}
