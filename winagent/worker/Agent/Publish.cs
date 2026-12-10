using System.Text.RegularExpressions;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed record PublishResult(bool Ok, int Code, string Kind, string Message, string OutputTail, string? ModId = null);

/// <summary>
/// Uploading to Paradox Mods with the game's own ModPublisher
/// (ModPublisher.exe &lt;NewVersion|Update&gt; &lt;PublishConfiguration.xml&gt; -c &lt;content&gt; -v).
/// The tool never runs Publish (a first upload is the owner's call).
/// </summary>
public static class Publish
{
    const long FrameworkMissing = 0x80008096; // .NET host: no compatible framework found

    public static readonly (string Rx, string Kind, string Message)[] KnownFailures =
    {
        (@"Could not auto log in|not logged in|You were not logged in|login failed", "pdx_login",
            "Paradox 계정 자동 로그인 실패: 이 PC에서 게임을 켜 Paradox 계정에 로그인한 뒤 종료해야 합니다."),
        (@"ACCESS_DENIED|IOERR_\d+|being used by another process", "locked", "파일이 잠겨 있습니다 (게임이 실행 중?)."),
        (@"Must be a string between \d+ and \d+ length", "field_length", "설명 등의 글자 수 제한을 넘었습니다."),
        (@"\bnot found\b.*\bmod\b|\bmod\b.*\bnot found\b|No mod with id", "mod_not_found", "ModId에 해당하는 모드를 찾지 못했습니다."),
        (@"Unhandled exception|System\.\w+Exception", "exception", "ModPublisher가 예외로 멈췄습니다."),
    };

    public static string? FindModPublisher(string? configured, string? gameDir)
    {
        var c = new List<string>();
        if (!string.IsNullOrEmpty(configured)) c.Add(Config.ExpandVars(configured));
        var env = Environment.GetEnvironmentVariable("CSII_MODPUBLISHERPATH");
        if (!string.IsNullOrEmpty(env)) c.Add(env);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment");
                if (k?.GetValue("CSII_MODPUBLISHERPATH") is string v && v != "") c.Add(v);
            }
            catch (Exception) { }
        }
        if (gameDir != null) c.Add(Path.Combine(gameDir, "Cities2_Data", "StreamingAssets", "~Tooling~", "ModPublisher", "ModPublisher.exe"));
        return c.FirstOrDefault(File.Exists);
    }

    public static string StageContent(string source, string dest)
    {
        if (!Directory.Exists(source)) throw new FileNotFoundException($"content folder {source} does not exist (did the build deploy?)");
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        string[] skip = { ".pdb", ".user", ".log" };
        void Copy(string s, string d)
        {
            Directory.CreateDirectory(d);
            foreach (var f in Directory.GetFiles(s))
                if (!skip.Any(x => f.EndsWith(x, StringComparison.OrdinalIgnoreCase))) File.Copy(f, Path.Combine(d, Path.GetFileName(f)));
            foreach (var sub in Directory.GetDirectories(s))
                if (!skip.Any(x => sub.EndsWith(x, StringComparison.OrdinalIgnoreCase))) Copy(sub, Path.Combine(d, Path.GetFileName(sub)));
        }
        Copy(source, dest);
        if (!Directory.EnumerateFiles(dest, "*.dll", SearchOption.AllDirectories).Any()) throw new FileNotFoundException($"no DLL in {source}");
        return dest;
    }

    public static PublishResult RunModPublisher(string exe, string verb, string configPath, string contentDir, Runner run,
        bool verbose = true, double timeoutS = 1200, string? cwd = null, string? logFile = null)
    {
        if (verb != "NewVersion" && verb != "Update") throw new ArgumentException($"the tool only runs NewVersion and Update (got {verb})");
        var argv = new List<string> { exe, verb, configPath, "-c", contentDir };
        if (verbose) argv.Add("-v");
        // ModPublisher is framework-dependent; "Major" lets it use a newer runtime only when its own is missing.
        IReadOnlyDictionary<string, string?>? env = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD"))
            ? new Dictionary<string, string?> { ["DOTNET_ROLL_FORWARD"] = "Major" } : null;
        // ModPublisher resolves Thumbnail/Screenshot paths against its working directory: run it from
        // the project folder, as the mod template does, or the page loses its thumbnail.
        var dir = cwd ?? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(configPath)))!;
        var r = run(argv, dir, timeoutS, null, logFile, env);
        if (r.Code == unchecked((int)FrameworkMissing) || (uint)r.Code == FrameworkMissing)
            return new PublishResult(false, r.Code, "dotnet_missing",
                "ModPublisher에 필요한 .NET 런타임이 없습니다 (종료 코드 0x80008096). PC에서 dotnet --list-runtimes로 확인하고 맞는 .NET 런타임을 설치하세요.", r.Tail(25));
        var o = r.Stdout + "\n" + r.Stderr;
        foreach (var (rx, kind, message) in KnownFailures)
            if (Regex.IsMatch(o, rx, RegexOptions.IgnoreCase)) return new PublishResult(false, r.Code, kind, message, r.Tail(25));
        if (r.TimedOut) return new PublishResult(false, r.Code, "timeout", "ModPublisher가 시간 안에 끝나지 않았습니다.", r.Tail(25));
        if (r.Code != 0) return new PublishResult(false, r.Code, "exit_code", $"ModPublisher 종료 코드 {r.Code}", r.Tail(25));
        var m = Regex.Match(o, @"\bId\s*[=:]\s*(\d+)");
        return new PublishResult(true, 0, "ok", "업로드 완료", r.Tail(15), m.Success ? m.Groups[1].Value : null);
    }
}
