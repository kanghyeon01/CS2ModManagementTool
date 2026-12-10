using System.Text.RegularExpressions;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class BuildResult
{
    public bool Ok;
    public List<Diagnostic> Diagnostics = new();
    public string OutputTail = "";
    public double DurationS;
    public bool TimedOut;

    public List<Diagnostic> Errors => Diagnostics.Where(d => d.Kind == "error").ToList();

    public string ErrorText(int limit = 80)
    {
        var t = BuildLog.Format(Diagnostics, limit, "error");
        return t != "" ? t : OutputTail;
    }
}

/// <summary>Building a mod with dotnet build against the installed game's assemblies.</summary>
public static class Build
{
    public static BuildResult DotnetBuild(string project, Runner run, string configuration = "Release",
        IReadOnlyDictionary<string, string>? properties = null, string dotnet = "dotnet", string? logFile = null, double timeoutS = 900)
    {
        var argv = new List<string> { dotnet, "build", project, "-c", configuration, "-nologo", "-v:minimal", "-p:TreatWarningsAsErrors=false" };
        if (properties != null) foreach (var (k, v) in properties) argv.Add($"-p:{k}={v}");
        var r = run(argv, Path.GetDirectoryName(Path.GetFullPath(project)), timeoutS, null, logFile,
            new Dictionary<string, string?> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["MSBUILDDISABLENODEREUSE"] = "1" });
        var diags = BuildLog.Parse(r.Stdout + "\n" + r.Stderr);
        return new BuildResult
        {
            Ok = r.Ok && !diags.Any(d => d.Kind == "error"),
            Diagnostics = diags,
            OutputTail = r.Tail(30),
            DurationS = r.DurationS,
            TimedOut = r.TimedOut,
        };
    }

    /// <summary>Adds game assemblies to the project's GameReference list (done by the tool, never by Claude).</summary>
    public static (string Text, List<string> Added) AddGameReferences(string csproj, IEnumerable<string> names, string managedDir)
    {
        var added = new List<string>();
        foreach (var raw in names)
        {
            var name = raw.Trim();
            if (!Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_.]{1,80}$")) continue;
            if (!File.Exists(Path.Combine(managedDir, name + ".dll"))) continue;
            if (Regex.IsMatch(csproj, "[\";]" + Regex.Escape(name) + "[\";]")) continue;
            var m = Regex.Match(csproj, "(<GameReference\\s+Include=\")([^\"]*)(\"\\s*/>)");
            if (!m.Success) break;
            var g = m.Groups[2];
            csproj = csproj[..g.Index] + g.Value + ";" + name + csproj[(g.Index + g.Length)..];
            added.Add(name);
        }
        return (csproj, added);
    }
}
