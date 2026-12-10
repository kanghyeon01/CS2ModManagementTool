using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class DiffReport
{
    public List<string> Added = new(), Removed = new(), Changed = new(), RelevantChanged = new(), RelevantRemoved = new();
    public string RelevantDiff = "";
    public bool Truncated;
}

/// <summary>
/// What changed in the game's code between two builds, narrowed to what the mods use. The
/// decompiled game code stays on this PC (it is the game's code): it is written under the cache
/// folder only and never committed or pushed.
/// </summary>
public static class ApiDiff
{
    static readonly Regex Ident = new(@"\b[A-Z][A-Za-z0-9_]{2,}\b", RegexOptions.CultureInvariant);

    /// <summary>Capitalised identifiers in the mods' sources (type and member names they may use).</summary>
    public static HashSet<string> CollectIdentifiers(IEnumerable<string> sourceDirs)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var suffixes = new[] { ".cs", ".mjs", ".js" };
        foreach (var root in sourceDirs)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var p in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!suffixes.Contains(Path.GetExtension(p).ToLowerInvariant())) continue;
                var parts = Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (parts.Contains(".git") || parts.Contains("bin") || parts.Contains("obj")) continue;
                try { foreach (Match m in Ident.Matches(File.ReadAllText(p))) found.Add(m.Value); }
                catch (IOException) { }
            }
        }
        return found;
    }

    static string TypeName(string rel)
    {
        var stem = Path.GetFileNameWithoutExtension(rel);
        return Regex.Replace(stem, @"`\d+$", "").Split('.')[^1];
    }

    static Dictionary<string, string> Index(string root)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(root)) return o;
        foreach (var p in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            o[Path.GetRelativePath(root, p).Replace('\\', '/')] = p;
        return o;
    }

    static string Hash(string p) => Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(p)));

    public static DiffReport DiffTrees(string oldRoot, string newRoot, HashSet<string> identifiers, Runner run, int maxDiffBytes = 400_000)
    {
        var old = Index(oldRoot);
        var nw = Index(newRoot);
        var rep = new DiffReport
        {
            Added = nw.Keys.Except(old.Keys).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Removed = old.Keys.Except(nw.Keys).OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
        foreach (var rel in old.Keys.Intersect(nw.Keys).OrderBy(x => x, StringComparer.Ordinal))
            if (Hash(old[rel]) != Hash(nw[rel])) rep.Changed.Add(rel);
        rep.RelevantChanged = rep.Changed.Where(r => identifiers.Contains(TypeName(r))).ToList();
        rep.RelevantRemoved = rep.Removed.Where(r => identifiers.Contains(TypeName(r))).ToList();
        var chunks = new StringBuilder();
        int size = 0;
        foreach (var rel in rep.RelevantChanged)
        {
            var text = UnifiedDiff(old[rel], nw[rel], "old/" + rel, "new/" + rel, run);
            if (size + text.Length > maxDiffBytes)
            {
                rep.Truncated = true;
                chunks.Append($"# ... diff of {rel} and later files left out (size cap); compare the trees directly\n");
                break;
            }
            chunks.Append(text);
            size += text.Length;
        }
        foreach (var rel in rep.RelevantRemoved) chunks.Append($"# REMOVED in the new build: {rel}\n");
        rep.RelevantDiff = chunks.ToString();
        return rep;
    }

    /// <summary>A unified diff with three lines of context (git does the diffing).</summary>
    static string UnifiedDiff(string a, string b, string fromLabel, string toLabel, Runner run)
    {
        var r = run(new[] { "git", "diff", "--no-index", "--no-color", "--no-ext-diff", "-U3", "--", a, b }, timeoutS: 120);
        var lines = Text.Lines(r.Stdout);
        int start = lines.FindIndex(l => l.StartsWith("--- "));
        if (start < 0) return "";
        var sb = new StringBuilder();
        sb.Append("--- ").Append(fromLabel).Append('\n');
        sb.Append("+++ ").Append(toLabel).Append('\n');
        foreach (var l in lines.Skip(start + 2)) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    public static string WriteReport(DiffReport rep, string outDir, string oldLabel, string newLabel, string oldRoot, string newRoot)
    {
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, "relevant.diff"), rep.RelevantDiff, new UTF8Encoding(false));
        var lines = new List<string>();
        foreach (var (tag, items) in new[] { ("A", rep.Added), ("D", rep.Removed), ("M", rep.Changed) })
            lines.AddRange(items.Select(i => $"{tag} {i}"));
        File.WriteAllText(Path.Combine(outDir, "changed-files.txt"), string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        var md = new List<string>
        {
            $"# Game code changes {oldLabel} -> {newLabel}", "",
            "Decompiled trees (read-only, local only, never copy large parts into a mod):", "",
            $"- old: `{oldRoot}`", $"- new: `{newRoot}`", "",
            $"{rep.Changed.Count} files changed, {rep.Added.Count} added, {rep.Removed.Count} removed in total.", "",
            $"## Changed types that the mods name ({rep.RelevantChanged.Count})", "",
        };
        md.AddRange(rep.RelevantChanged.Take(300).Select(r => $"- `{r}`"));
        md.AddRange(new[] { "", $"## Removed types that the mods name ({rep.RelevantRemoved.Count})", "" });
        md.AddRange(rep.RelevantRemoved.Take(300).Select(r => $"- `{r}`"));
        md.AddRange(new[] { "", $"Diffs of the changed types: `relevant.diff`{(rep.Truncated ? " (cut at the size cap)" : "")}.",
            "Every changed file: `changed-files.txt` (A = added, D = removed, M = changed).", "" });
        var path = Path.Combine(outDir, "summary.md");
        File.WriteAllText(path, string.Join("\n", md), new UTF8Encoding(false));
        return path;
    }
}
