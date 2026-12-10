using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

/// <summary>
/// Copies of the game's assemblies per build (taken before Steam updates the game in place) and
/// their decompiled C# (ilspycmd) for the API diff. Everything stays in the local cache folder.
/// </summary>
public static class Decompile
{
    public static string ManagedDirOf(string gameDir) => Path.Combine(gameDir, "Cities2_Data", "Managed");

    static string Sha256(string p)
    {
        using var f = File.OpenRead(p);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    public static string? BackupManaged(string managed, string build, string cacheDir, IEnumerable<string> assemblies)
    {
        if (string.IsNullOrEmpty(build)) return null;
        var dest = Path.Combine(cacheDir, "managed", build);
        var manifest = Path.Combine(dest, "MANIFEST.json");
        if (File.Exists(manifest)) return dest;
        Directory.CreateDirectory(dest);
        var files = new JsonObject();
        foreach (var name in assemblies)
        {
            var src = Path.Combine(managed, name + ".dll");
            if (!File.Exists(src)) continue;
            File.Copy(src, Path.Combine(dest, Path.GetFileName(src)), true);
            files[Path.GetFileName(src)] = Sha256(src);
        }
        File.WriteAllText(manifest, new JsonObject { ["build"] = build, ["files"] = files }.ToJsonString(Text.JsonIndented));
        Log.Info("decompile", $"backed up {files.Count} assemblies of build {build}");
        return dest;
    }

    public static string? Run(string dllDir, string build, string cacheDir, IEnumerable<string> assemblies, Runner run,
        string ilspycmd = "ilspycmd", string? referenceDir = null, double timeoutS = 1800, string? logFile = null)
    {
        var outRoot = Path.Combine(cacheDir, "decompiled", build);
        var marker = Path.Combine(outRoot, ".complete");
        if (File.Exists(marker)) return outRoot;
        Directory.CreateDirectory(outRoot);
        bool okAny = false;
        foreach (var name in assemblies)
        {
            var dll = Path.Combine(dllDir, name + ".dll");
            if (!File.Exists(dll)) continue;
            var o = Path.Combine(outRoot, name);
            if (Directory.Exists(o) && Directory.EnumerateFiles(o, "*.cs", SearchOption.AllDirectories).Any()) { okAny = true; continue; }
            var plain = new List<string> { ilspycmd, "-p", "-o", o, "--disable-updatecheck", dll };
            var argv = new List<string>(plain);
            if (referenceDir != null) argv.InsertRange(1, new[] { "-r", referenceDir });
            var r = run(argv, null, timeoutS, null, logFile);
            if (!r.Ok && referenceDir != null) r = run(plain, null, timeoutS, null, logFile);
            if (r.Ok) okAny = true;
            else Log.Warn("decompile", $"ilspycmd failed for {name}: {r.Tail(5)}");
        }
        if (!okAny) return null;
        File.WriteAllText(marker, build);
        return outRoot;
    }

    /// <summary>Keeps the newest keep builds of each cache kind.</summary>
    public static void Prune(string cacheDir, int keep = 3)
    {
        foreach (var kind in new[] { "managed", "decompiled" })
        {
            var root = Path.Combine(cacheDir, kind);
            if (!Directory.Exists(root)) continue;
            foreach (var old in new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).Skip(keep))
                try { old.Delete(true); } catch (Exception) { }
        }
    }
}
