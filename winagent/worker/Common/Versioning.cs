using System.Globalization;
using System.Text.RegularExpressions;

namespace Cs2mmt.Common;

public sealed class VersionException : Exception
{
    public VersionException(string message) : base(message) { }
}

/// <summary>Game versions look like 1.6.2f1.</summary>
public sealed record GameVersion(int Major, int Minor, int Patch, string Suffix = "")
{
    public override string ToString() => $"{Major}.{Minor}.{Patch}{Suffix}";
}

/// <summary>
/// Mod versions follow MAJOR.MINOR.PATCH and must stay numeric: the game parses the UI module's
/// "Version:" header as a number. Two-part versions grow a third part when bumped.
/// </summary>
public static class Versioning
{
    static readonly Regex Numeric = new(@"^\d+(\.\d+){0,3}$", RegexOptions.CultureInvariant);
    static readonly Regex Game = new(@"(\d+)\.(\d+)(?:\.(\d+))?([A-Za-z][A-Za-z0-9]*)?", RegexOptions.CultureInvariant);

    public static bool IsNumericVersion(string text) => Numeric.IsMatch(text.Trim());

    public static int[] ParseModVersion(string text)
    {
        text = text.Trim();
        if (!IsNumericVersion(text)) throw new VersionException($"not a numeric version: '{text}'");
        return text.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
    }

    public static string BumpModVersion(string text, string part = "patch")
    {
        var parts = ParseModVersion(text).ToList();
        while (parts.Count < 3) parts.Add(0);
        switch (part)
        {
            case "major":
                parts = new List<int> { parts[0] + 1, 0, 0 }.Concat(Enumerable.Repeat(0, parts.Count - 3)).ToList();
                break;
            case "minor":
                parts = new List<int> { parts[0], parts[1] + 1, 0 }.Concat(Enumerable.Repeat(0, parts.Count - 3)).ToList();
                break;
            case "patch":
                parts[2] += 1;
                for (int i = 3; i < parts.Count; i++) parts[i] = 0;
                break;
            default:
                throw new VersionException($"unknown version part: '{part}'");
        }
        int keep = Math.Max(3, text.Trim().Split('.').Length);
        return string.Join(".", parts.Take(keep));
    }

    /// <summary>Parses '1.6.2f1' (also '1.6.2', '1.6') from any text; null when there is none.</summary>
    public static GameVersion? ParseGameVersion(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = Game.Match(text);
        if (!m.Success) return null;
        return new GameVersion(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0, m.Groups[4].Success ? m.Groups[4].Value : "");
    }

    /// <summary>The PublishConfiguration GameVersion value for a game version, e.g. '1.6.*'.</summary>
    public static string Wildcard(GameVersion v) => $"{v.Major}.{v.Minor}.*";

    /// <summary>True when a GameVersion value such as '1.6.*' or '1.*' or '1.6.2' covers the version.</summary>
    public static bool WildcardMatches(string pattern, GameVersion v)
    {
        pattern = pattern.Trim();
        if (pattern == "" || pattern == "*") return true;
        var parts = pattern.Split('.');
        var actual = new[] { v.Major.ToString(CultureInfo.InvariantCulture), v.Minor.ToString(CultureInfo.InvariantCulture), v.Patch.ToString(CultureInfo.InvariantCulture) + v.Suffix };
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p == "*") return true;
            if (i >= actual.Length) return false;
            if (i == 2)
            {
                if (p.Length > 0 && p.All(char.IsAsciiDigit))
                {
                    if (int.Parse(p, CultureInfo.InvariantCulture) != v.Patch) return false;
                }
                else if (p != actual[2]) return false;
            }
            else if (p != actual[i]) return false;
        }
        return parts.Length >= 2;
    }
}
