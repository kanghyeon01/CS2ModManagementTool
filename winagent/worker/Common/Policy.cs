using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class FileChange
{
    public string Path;
    public string? OldPath;
    public string Status = "modified"; // added / deleted / modified / renamed / binary
    public List<(int Line, string Text)> Added = new();
    public List<string> Removed = new();
    public string? ModeChange;
    public FileChange(string path) { Path = path; }
}

public sealed class PolicyConfig
{
    public List<string> AllowedGlobs = new()
    {
        "*.cs", "**/*.cs", "UI/*.mjs", "UI/**/*.mjs", "UI/*.js", "UI/**/*.js", "UI/*.css", "UI/**/*.css",
        "docs/*.md", "docs/**/*.md", "README.md", "Properties/PublishConfiguration.xml",
    };
    public List<string> ForbiddenGlobs = new()
    {
        "*.csproj", "**/*.csproj", "*.props", "**/*.props", "*.targets", "**/*.targets", "Directory.Build.*", "**/Directory.Build.*",
        "*.sln", "nuget.config", "NuGet.Config", ".github/**", ".claude/**", "**/.claude/**", "CLAUDE.md", "**/CLAUDE.md", ".mcp.json",
        "*.ps1", "**/*.ps1", "*.bat", "**/*.bat", "*.cmd", "**/*.cmd", "*.sh", "**/*.sh", "*.dll", "**/*.dll", "*.exe", "**/*.exe",
        ".gitignore", ".gitattributes", "LICENSE", "LICENSE.*",
    };
    public int MaxFiles = 25;
    public int MaxChangedLines = 1500;
    public bool AllowDeletions = false;
    // Files only the tool itself edits (version, change log); Claude's edits to them are refused.
    public List<string> ToolOwned = new() { "Properties/PublishConfiguration.xml" };

    public static PolicyConfig FromDict(Dictionary<string, object?> d)
    {
        var c = new PolicyConfig();
        if (d.TryGetValue("max_files", out var mf) && mf != null) c.MaxFiles = Convert.ToInt32(mf, System.Globalization.CultureInfo.InvariantCulture);
        if (d.TryGetValue("max_changed_lines", out var ml) && ml != null) c.MaxChangedLines = Convert.ToInt32(ml, System.Globalization.CultureInfo.InvariantCulture);
        if (d.TryGetValue("allow_deletions", out var ad) && ad is bool b) c.AllowDeletions = b;
        if (d.TryGetValue("extra_allowed_globs", out var ea) && ea is List<object?> eal) c.AllowedGlobs.AddRange(eal.Select(Config.ToStr));
        if (d.TryGetValue("extra_forbidden_globs", out var ef) && ef is List<object?> efl) c.ForbiddenGlobs.AddRange(efl.Select(Config.ToStr));
        return c;
    }
}

public sealed record PolicyResult(bool Ok, List<string> Violations, int Files, int AddedLines, int RemovedLines)
{
    public string Summary()
    {
        var text = $"policy {(Ok ? "passed" : "FAILED")}: {Files} files, +{AddedLines}/-{RemovedLines} lines";
        if (Violations.Count > 0) text += "\n" + string.Join("\n", Violations.Select(v => "  - " + v));
        return text;
    }
}

/// <summary>
/// Gate on what an automated change may touch before it can be published: only source files,
/// no networking, processes, native code, dynamic loading, registry or file deletion in added
/// lines, no secrets, and the change must stay small. Only added lines are looked at.
/// </summary>
public static class Policy
{
    static readonly Regex Hunk = new(@"^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant);

    static string StripPrefix(string p)
    {
        p = p.Trim();
        if (p.Length >= 2 && p.StartsWith('"') && p.EndsWith('"')) p = p.Substring(1, p.Length - 2);
        if (p.StartsWith("a/") || p.StartsWith("b/")) return p.Substring(2);
        return p;
    }

    /// <summary>Parses git diff output (any context size).</summary>
    public static List<FileChange> ParseUnifiedDiff(string text)
    {
        var files = new List<FileChange>();
        FileChange? cur = null;
        int newLine = 0;
        bool inHunk = false;
        foreach (var line in Text.Lines(text))
        {
            if (line.StartsWith("diff --git "))
            {
                var m = Regex.Match(line, "^diff --git (?:\"?a/(.+?)\"?) (?:\"?b/(.+?)\"?)$");
                var path = m.Success ? m.Groups[2].Value : line.Split(" b/")[^1];
                cur = new FileChange(path);
                files.Add(cur);
                inHunk = false;
                continue;
            }
            if (cur == null) continue;
            if (line.StartsWith("new file mode")) { cur.Status = "added"; continue; }
            if (line.StartsWith("deleted file mode")) { cur.Status = "deleted"; continue; }
            if (line.StartsWith("old mode") || line.StartsWith("new mode")) { cur.ModeChange = line; continue; }
            if (line.StartsWith("rename from ")) { cur.OldPath = line.Substring(12); cur.Status = "renamed"; continue; }
            if (line.StartsWith("rename to ")) { cur.Path = line.Substring(10); continue; }
            if (line.StartsWith("Binary files ") || line.StartsWith("GIT binary patch")) { cur.Status = "binary"; continue; }
            if (line.StartsWith("--- ") && !inHunk) continue;
            if (line.StartsWith("+++ ") && !inHunk)
            {
                var target = StripPrefix(line.Substring(4));
                if (target != "/dev/null") cur.Path = target;
                continue;
            }
            var h = Hunk.Match(line);
            if (h.Success) { newLine = int.Parse(h.Groups[1].Value); inHunk = true; continue; }
            if (!inHunk) continue;
            if (line.StartsWith('+')) { cur.Added.Add((newLine, line.Substring(1))); newLine++; }
            else if (line.StartsWith('-')) cur.Removed.Add(line.Substring(1));
            else if (line.StartsWith(' ') || line == "") newLine++;
        }
        return files;
    }

    // Kept deliberately broad: a false alarm only means the owner is asked, a miss could ship
    // something harmful to every player.
    static readonly (Regex Rx, string What)[] CsForbidden =
    {
        (R(@"\bSystem\.Net\b|\bHttpClient\b|\bWebClient\b|\bWebRequest\b|\bHttpWebRequest\b|\bTcpClient\b|\bUdpClient\b|\bSockets?\b|\bUnityWebRequest\b"), "network access"),
        (R(@"\bSystem\.Diagnostics\.Process\b|\bProcess\.Start\b|\bProcessStartInfo\b"), "starting processes"),
        (R(@"\[\s*DllImport\b|\bLibraryImport\b|\bMarshal\.GetDelegateForFunctionPointer\b|\bextern\s+(?!alias)\w"), "native code"),
        (R(@"\bAssembly\.(Load|LoadFrom|LoadFile|UnsafeLoadFrom)\b|\bAppDomain\b|\bSystem\.Reflection\.Emit\b|\bActivator\.CreateInstanceFrom\b"), "loading code at run time"),
        (R(@"\bMicrosoft\.Win32\b|\bRegistry\.\w"), "the Windows registry"),
        (R(@"\b(File|Directory)\.(Delete|Move|Replace)\b|\bFileInfo\b.*\.Delete\b"), "deleting or moving files"),
        (R(@"\bEnvironment\.(Exit|FailFast|SetEnvironmentVariable)\b|\bApplication\.Quit\b"), "ending the game or changing the environment"),
        (R(@"\bConvert\.FromBase64String\b|\bSystem\.Security\.Cryptography\b"), "decoding hidden payloads"),
        (R(@"https?://"), "a web address in code"),
    };
    static readonly (Regex Rx, string What)[] JsForbidden =
    {
        (R(@"\bfetch\s*\(|\bXMLHttpRequest\b|\bWebSocket\b|\bEventSource\b|\bnavigator\.sendBeacon\b"), "network access"),
        (R("\\beval\\s*\\(|\\bnew\\s+Function\\s*\\(|\\bsetTimeout\\s*\\(\\s*['\"`]|\\bsetInterval\\s*\\(\\s*['\"`]"), "running strings as code"),
        (R(@"\bimport\s*\("), "dynamic import"),
        (R(@"https?://"), "a web address in code"),
        (R(@"\batob\s*\(|\bString\.fromCharCode\s*\("), "decoding hidden payloads"),
    };
    static readonly (Regex Rx, string What)[] MdForbidden = { (R(@"https?://"), "a new web address in the documentation") };

    static Regex R(string p) => new(p, RegexOptions.CultureInvariant);

    static bool Matches(string path, IEnumerable<string> globs) => globs.Any(g => Text.FnMatch(path, g));

    static readonly Regex Tokenish = new(@"[A-Za-z0-9+/=_\-]{32,}", RegexOptions.CultureInvariant);

    static double Entropy(string s)
    {
        if (s.Length == 0) return 0;
        var counts = s.GroupBy(c => c).Select(g => g.Count());
        double n = s.Length;
        return -counts.Sum(c => c / n * Math.Log2(c / n));
    }

    /// <summary>A long random-looking run of characters (a token, a key, an encoded payload).</summary>
    public static string? LooksLikeSecret(string text)
    {
        foreach (Match m in Tokenish.Matches(text))
        {
            var s = m.Value;
            if (s.All(char.IsAsciiDigit)) continue;
            int mix = (Regex.IsMatch(s, "[a-z]") ? 1 : 0) + (Regex.IsMatch(s, "[A-Z]") ? 1 : 0) + (Regex.IsMatch(s, "[0-9]") ? 1 : 0);
            if (mix >= 3 && Entropy(s) >= 4.0) return s;
        }
        return null;
    }

    public static PolicyResult CheckDiff(List<FileChange> changes, PolicyConfig? config = null, bool toolEditsAllowed = false, IEnumerable<string>? secrets = null)
    {
        var cfg = config ?? new PolicyConfig();
        var v = new List<string>();
        var secretValues = (secrets ?? Array.Empty<string>()).Where(s => !string.IsNullOrEmpty(s) && s.Length >= 8).ToList();
        int added = changes.Sum(c => c.Added.Count), removed = changes.Sum(c => c.Removed.Count);
        if (changes.Count > cfg.MaxFiles) v.Add($"{changes.Count} files changed (limit {cfg.MaxFiles})");
        if (added + removed > cfg.MaxChangedLines) v.Add($"{added + removed} lines changed (limit {cfg.MaxChangedLines})");
        foreach (var c in changes)
        {
            var paths = new List<string> { c.Path };
            if (c.OldPath != null) paths.Add(c.OldPath);
            foreach (var p in paths)
            {
                if (Matches(p, cfg.ForbiddenGlobs)) v.Add($"{p}: this kind of file may not be changed automatically");
                else if (!Matches(p, cfg.AllowedGlobs)) v.Add($"{p}: not in the list of files that may change");
                else if (Matches(p, cfg.ToolOwned) && !toolEditsAllowed) v.Add($"{p}: only the tool itself edits this file");
            }
            if (c.Status == "binary") v.Add($"{c.Path}: binary change");
            if (c.Status == "deleted" && !cfg.AllowDeletions) v.Add($"{c.Path}: file deleted");
            if (c.ModeChange != null) v.Add($"{c.Path}: file mode changed ({c.ModeChange})");
            var lower = c.Path.ToLowerInvariant();
            var rules = lower.EndsWith(".cs") ? CsForbidden
                : lower.EndsWith(".mjs") || lower.EndsWith(".js") ? JsForbidden
                : lower.EndsWith(".md") ? MdForbidden
                : Array.Empty<(Regex, string)>();
            foreach (var (lineNo, text) in c.Added)
            {
                var stripped = text.Trim();
                if (secretValues.Any(s => text.Contains(s, StringComparison.Ordinal)))
                {
                    v.Add($"{c.Path}:{lineNo}: contains one of the agent's own credentials");
                    continue;
                }
                var tok = lower.EndsWith(".md") ? null : LooksLikeSecret(text);
                if (tok != null)
                {
                    v.Add($"{c.Path}:{lineNo}: a long random-looking string (key, token or encoded data?): {Text.Left(tok, 12)}...");
                    continue;
                }
                if (stripped.StartsWith("//") && stripped.Contains("http") && !Regex.IsMatch(stripped, @"\b(fetch|Process|DllImport)\b"))
                    continue; // a web address in a code comment (a reference to a spec) is harmless
                foreach (var (rx, what) in rules)
                {
                    if (rx.IsMatch(text))
                    {
                        v.Add($"{c.Path}:{lineNo}: {what} ({Text.Left(stripped, 120)})");
                        break;
                    }
                }
            }
        }
        return new PolicyResult(v.Count == 0, v, changes.Count, added, removed);
    }
}
