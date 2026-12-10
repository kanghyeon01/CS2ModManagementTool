using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed record LogFile(string Name, string Text);

public sealed class ModVerdict
{
    public string ModId = "";
    public bool Loaded;
    public Dictionary<string, bool> Expectations = new(); // insertion order kept
    public List<string> ExpectationOrder = new();
    public List<string> Errors = new();
    public bool LogFound;

    public bool Ok => Loaded && Expectations.Values.All(x => x) && Errors.Count == 0;

    public IEnumerable<string> Missing => ExpectationOrder.Where(k => !Expectations[k]);

    public string Summary()
    {
        var parts = new List<string> { Loaded ? "loaded" : "NOT LOADED" };
        var missing = Missing.ToList();
        if (missing.Count > 0) parts.Add("missing log lines: " + string.Join(", ", missing));
        if (Errors.Count > 0) parts.Add($"{Errors.Count} error(s)");
        return $"{ModId}: {string.Join("; ", parts)}";
    }
}

public sealed record ModLogSpec(string Id, List<string> Identifiers, List<string> LogNames, List<string> SmokeExpect);

/// <summary>
/// Reading the game's logs after a smoke test and deciding, per mod, whether it ran cleanly. An
/// error belongs to a mod when the error line or the stack trace under it names one of the mod's
/// identifiers (its namespace or assembly name), or when it is in the mod's own log.
/// </summary>
public static class LogScan
{
    static readonly Regex ErrorMarkers = new(
        @"(\[ERROR\]|\[CRITICAL\]|\[FATAL\]|[A-Za-z]*Exception\b(?!s? (?:handled|ignored))|\bERROR\b|Unknown element type|Error: )",
        RegexOptions.CultureInvariant);
    static readonly Regex NotAnError = new(@"(no errors|0 errors|ErrorCount\s*=\s*0|errors?: 0\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex StackFrame = new(@"^\s+(at |\S+\.\S+\s*\(|\[0x[0-9a-f]+\])", RegexOptions.CultureInvariant);

    static IEnumerable<List<string>> Blocks(string text)
    {
        var lines = Text.Lines(text);
        int i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (ErrorMarkers.IsMatch(line) && !NotAnError.IsMatch(line))
            {
                var block = new List<string> { line };
                int j = i + 1;
                while (j < lines.Count && block.Count < 40 && (StackFrame.IsMatch(lines[j]) || lines[j].StartsWith("  ") || lines[j].StartsWith("\t")
                       || lines[j].StartsWith("Rethrow") || lines[j].StartsWith("--- End")))
                {
                    block.Add(lines[j]);
                    j++;
                }
                yield return block;
                i = j;
            }
            else i++;
        }
    }

    public static List<ModVerdict> Scan(IReadOnlyList<LogFile> logs, IEnumerable<ModLogSpec> mods, JsonArray? harnessErrors = null, IEnumerable<string>? ignore = null)
    {
        var ignoreRx = (ignore ?? Array.Empty<string>()).Select(p => Text.PyRegex(p)).ToList();
        var byName = new Dictionary<string, LogFile>();
        foreach (var l in logs) byName[l.Name.ToLowerInvariant()] = l;
        var verdicts = new List<ModVerdict>();
        foreach (var mod in mods)
        {
            var ids = mod.Identifiers.Where(x => x != "").ToList();
            Regex? idRx = ids.Count > 0 ? new Regex(string.Join("|", ids.Select(Regex.Escape)), RegexOptions.CultureInvariant) : null;
            var own = new List<LogFile>();
            foreach (var name in mod.LogNames)
            {
                if (byName.TryGetValue((name + ".log").ToLowerInvariant(), out var lf) || byName.TryGetValue(name.ToLowerInvariant(), out lf))
                    own.Add(lf);
            }
            var ownText = string.Join("\n", own.Select(l => l.Text));
            var v = new ModVerdict { ModId = mod.Id, LogFound = own.Count > 0 };
            v.Loaded = own.Count > 0 && (ownText.Contains("OnLoad") || ownText.Trim() != "");
            foreach (var rx in mod.SmokeExpect)
            {
                if (!v.Expectations.ContainsKey(rx)) v.ExpectationOrder.Add(rx);
                v.Expectations[rx] = Text.PyRegex(rx).IsMatch(ownText);
            }
            var seen = new HashSet<string>();
            foreach (var lf in logs)
            {
                bool isOwn = own.Contains(lf);
                foreach (var block in Blocks(lf.Text))
                {
                    var joined = string.Join("\n", block);
                    if (ignoreRx.Any(r => r.IsMatch(joined))) continue;
                    if (isOwn || (idRx != null && idRx.IsMatch(joined)))
                    {
                        var key = Text.Right(block[0].Trim(), 200);
                        if (!seen.Add(key)) continue;
                        v.Errors.Add($"[{lf.Name}] {Text.Left(joined, 1500)}");
                    }
                }
            }
            if (harnessErrors != null)
            {
                foreach (var he in harnessErrors)
                {
                    var msg = Text.Str(he, "message") ?? "";
                    var text = msg + "\n" + (Text.Str(he, "stack") ?? "");
                    if (idRx != null && idRx.IsMatch(text) && !ignoreRx.Any(r => r.IsMatch(text)))
                    {
                        var key = Text.Right(msg, 200);
                        if (seen.Add(key)) v.Errors.Add($"[harness {Text.Str(he, "type") ?? ""}] {Text.Left(text, 1500)}");
                    }
                }
            }
            verdicts.Add(v);
        }
        return verdicts;
    }

    public static List<LogFile> Read(IEnumerable<string> paths, double? sinceEpoch = null, long maxBytes = 4_000_000)
    {
        var o = new List<LogFile>();
        foreach (var p in paths)
        {
            FileInfo fi;
            try { fi = new FileInfo(p); if (!fi.Exists) continue; }
            catch (Exception) { continue; }
            var mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
            if (sinceEpoch.HasValue && mtime + 2 < sinceEpoch.Value) continue;
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length > maxBytes) fs.Seek(fs.Length - maxBytes, SeekOrigin.Begin);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                o.Add(new LogFile(Path.GetFileName(p), new UTF8Encoding(false, false).GetString(ms.ToArray())));
            }
            catch (IOException) { }
        }
        return o;
    }
}
