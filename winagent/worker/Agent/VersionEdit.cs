using System.Text;
using System.Text.RegularExpressions;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class ReleaseEdit
{
    public string OldVersion = "", NewVersion = "";
    public List<string> FilesChanged = new();
    public string? GameVersionValue;
}

/// <summary>
/// Preparing a release: the PATCH part goes up by one, every file that carries the version gets
/// the same number, and the change log is written as the English block, a blank line, then the
/// Korean block, each headed by the version. Done by the tool, never by Claude.
/// </summary>
public static class VersionEdit
{
    static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };

    public static string ReadText(string path)
    {
        var data = File.ReadAllBytes(path);
        int off = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(data, off, data.Length - off);
    }

    /// <summary>Writes UTF-8, keeping a byte order mark and CRLF line ends if the file had them.</summary>
    public static void WriteText(string path, string text)
    {
        bool bom = false, crlf = false;
        if (File.Exists(path))
        {
            var old = File.ReadAllBytes(path);
            bom = old.Length >= 3 && old[0] == 0xEF && old[1] == 0xBB && old[2] == 0xBF;
            for (int i = 0; i + 1 < old.Length; i++) if (old[i] == '\r' && old[i + 1] == '\n') { crlf = true; break; }
        }
        var o = text.Replace("\r\n", "\n");
        if (crlf) o = o.Replace("\n", "\r\n");
        var bytes = new UTF8Encoding(false).GetBytes(o);
        using var f = File.Create(path);
        if (bom) f.Write(Bom);
        f.Write(bytes);
    }

    static List<string> CleanLines(IEnumerable<string> lines)
    {
        var o = new List<string>();
        foreach (var raw in lines)
        {
            var line = string.Join(" ", (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (line == "") continue;
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = line[2..];
            o.Add("- " + line);
        }
        return o;
    }

    public static string FormatChangelog(string version, IEnumerable<string> en, IEnumerable<string> ko)
    {
        var e = CleanLines(en); if (e.Count == 0) e.Add("- Maintenance update.");
        var k = CleanLines(ko); if (k.Count == 0) k.Add("- 유지보수 업데이트입니다.");
        return $"{version}\n{string.Join("\n", e)}\n\n{version}\n{string.Join("\n", k)}";
    }

    static string? ReplaceVersion(string text, Regex pattern, string newVersion)
    {
        var m = pattern.Match(text);
        if (!m.Success) return null;
        var g = m.Groups["v"];
        return text[..g.Index] + newVersion + text[(g.Index + g.Length)..];
    }

    public static ReleaseEdit PrepareRelease(string modDir, ModSpec spec, IEnumerable<string> en, IEnumerable<string> ko, GameVersion? game = null, string bump = "patch")
    {
        var cfgPath = Path.Combine(modDir, spec.PublishConfig);
        var text = ReadText(cfgPath);
        var info = PublishConfig.ReadInfo(text);
        var old = info.ModVersion;
        var nv = Versioning.BumpModVersion(old, bump);
        text = PublishConfig.SetValue(text, "ModVersion", nv);
        text = PublishConfig.SetText(text, "ChangeLog", FormatChangelog(nv, en, ko), insertAfter: "ModVersion");
        var edit = new ReleaseEdit { OldVersion = old, NewVersion = nv, FilesChanged = { spec.PublishConfig } };
        if (game != null && info.GameVersion != "" && !Versioning.WildcardMatches(info.GameVersion, game))
        {
            var value = Versioning.Wildcard(game);
            text = PublishConfig.SetValue(text, "GameVersion", value, insertAfter: "ChangeLog");
            edit.GameVersionValue = value;
        }
        WriteText(cfgPath, text);
        foreach (var loc in spec.VersionFiles)
        {
            var p = Path.Combine(modDir, loc.Path);
            if (!File.Exists(p)) continue;
            var body = ReadText(p);
            var changed = ReplaceVersion(body, loc.Compiled(), nv);
            if (changed != null && changed != body) { WriteText(p, changed); edit.FilesChanged.Add(loc.Path); }
        }
        if (spec.ReadmeGameVersion != null && game != null)
        {
            var p = Path.Combine(modDir, spec.ReadmeGameVersion.Path);
            if (File.Exists(p))
            {
                var body = ReadText(p);
                var changed = ReplaceVersion(body, spec.ReadmeGameVersion.Compiled(), game.ToString());
                if (changed != null && changed != body) { WriteText(p, changed); edit.FilesChanged.Add(spec.ReadmeGameVersion.Path); }
            }
        }
        return edit;
    }

    /// <summary>For a mod that needed no change: widen GameVersion when the game left the declared line.</summary>
    public static string? UpdateGameVersionOnly(string modDir, ModSpec spec, GameVersion game)
    {
        var cfgPath = Path.Combine(modDir, spec.PublishConfig);
        var text = ReadText(cfgPath);
        var info = PublishConfig.ReadInfo(text);
        if (info.GameVersion == "" || Versioning.WildcardMatches(info.GameVersion, game)) return null;
        var value = Versioning.Wildcard(game);
        WriteText(cfgPath, PublishConfig.SetValue(text, "GameVersion", value));
        return value;
    }
}
