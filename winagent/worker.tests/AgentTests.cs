using System.Text;
using Cs2mmt.Agent;
using Cs2mmt.Common;
using Xunit;

namespace Cs2mmt.Worker.Tests;

public sealed class TempDir : IDisposable
{
    public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cs2mmt-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string this[string rel] => System.IO.Path.Combine(Path, rel);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class AgentTests
{
    static readonly string Root = FindRoot();
    static readonly string Fix = Path.Combine(Root, "tests", "fixtures");

    static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "config", "mods.toml"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    static string CopyMod(string dir)
    {
        var mod = Path.Combine(dir, "RealisticAviation");
        Directory.CreateDirectory(Path.Combine(mod, "Properties"));
        Directory.CreateDirectory(Path.Combine(mod, "UI"));
        File.Copy(Path.Combine(Fix, "RealisticAviation.PublishConfiguration.xml"), Path.Combine(mod, "Properties", "PublishConfiguration.xml"));
        File.WriteAllText(Path.Combine(mod, "UI", "RealisticAviation.mjs"), File.ReadAllText(Path.Combine(Fix, "RealisticAviation.mjs.head")) + "const x = 1;\n");
        File.WriteAllText(Path.Combine(mod, "README.md"), "# RA\n\n- Built and tested on game version **1.6.2f1**.\n- Other line.\n");
        return mod;
    }

    static ModSpec Spec() => Registry.Load(Path.Combine(Root, "config", "mods.toml")).Get("RealisticAviation");
    static string Cfg(string mod) => File.ReadAllText(Path.Combine(mod, "Properties", "PublishConfiguration.xml"), Encoding.UTF8);

    [Fact]
    public void PrepareReleaseUpdatesEveryVersionPlace()
    {
        using var t = new TempDir();
        var mod = CopyMod(t.Path);
        var before = Cfg(mod);
        var edit = VersionEdit.PrepareRelease(mod, Spec(), new[] { "Updated for game version 1.7.0f1." },
            new[] { "게임 버전 1.7.0f1에 맞게 수정했습니다." }, new GameVersion(1, 7, 0, "f1"));
        Assert.Equal(("1.3.0", "1.3.1"), (edit.OldVersion, edit.NewVersion));
        Assert.Equal("1.7.*", edit.GameVersionValue);
        var info = PublishConfig.ReadInfo(Cfg(mod));
        Assert.Equal("1.3.1", info.ModVersion);
        Assert.Equal("1.7.*", info.GameVersion);
        Assert.Equal("1.3.1\n- Updated for game version 1.7.0f1.\n\n1.3.1\n- 게임 버전 1.7.0f1에 맞게 수정했습니다.", info.ChangeLog);
        Assert.Equal(PublishConfig.ReadInfo(before).LongDescription, info.LongDescription);
        Assert.Contains(" * Version: 1.3.1", File.ReadAllText(Path.Combine(mod, "UI", "RealisticAviation.mjs")));
        Assert.Contains("Built and tested on game version **1.7.0f1**.", File.ReadAllText(Path.Combine(mod, "README.md")));
        Assert.Equal(new[] { "Properties/PublishConfiguration.xml", "README.md", "UI/RealisticAviation.mjs" }, edit.FilesChanged.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void GameVersionKeptWhenStillCovered()
    {
        using var t = new TempDir();
        var mod = CopyMod(t.Path);
        var edit = VersionEdit.PrepareRelease(mod, Spec(), Array.Empty<string>(), Array.Empty<string>(), new GameVersion(1, 6, 3, "f1"));
        Assert.Null(edit.GameVersionValue);
        Assert.Equal("1.6.*", PublishConfig.ReadInfo(Cfg(mod)).GameVersion);
        Assert.Equal("2.0.0\n- Maintenance update.\n\n2.0.0\n- 유지보수 업데이트입니다.", VersionEdit.FormatChangelog("2.0.0", Array.Empty<string>(), Array.Empty<string>()));
        var mod2 = CopyMod(t["b"]);
        Assert.Null(VersionEdit.UpdateGameVersionOnly(mod2, Spec(), new GameVersion(1, 6, 9)));
        Assert.Equal("1.8.*", VersionEdit.UpdateGameVersionOnly(mod2, Spec(), new GameVersion(1, 8, 0)));
    }

    [Fact]
    public void WriteKeepsCrlfAndBom()
    {
        using var t = new TempDir();
        var p = t["f.xml"];
        File.WriteAllBytes(p, Encoding.UTF8.GetPreamble().Concat(Encoding.ASCII.GetBytes("<a>\r\n<b/>\r\n</a>\r\n")).ToArray());
        VersionEdit.WriteText(p, VersionEdit.ReadText(p).Replace("<b/>", "<c/>"));
        Assert.Equal(Encoding.UTF8.GetPreamble().Concat(Encoding.ASCII.GetBytes("<a>\r\n<c/>\r\n</a>\r\n")), File.ReadAllBytes(p));
    }

    static AgentContext Ctx(string dir, Dictionary<string, object?> secrets)
    {
        var cfg = new Config(new Dictionary<string, object?>
        {
            ["secrets"] = secrets,
            ["agent"] = new Dictionary<string, object?> { ["workspace"] = dir },
        }, Path.Combine(dir, "agent.toml"));
        return new AgentContext(cfg, new Registry(new List<ModSpec>(), new Dictionary<string, object?>()),
            new Controllers(new List<ControllerRef> { new("nas", "http://127.0.0.1:9") }, "t"), new AgentState(Path.Combine(dir, "state.json")), Proc.Run, _ => { });
    }

    [Fact]
    public void SubscriptionTokenIsNotOverriddenByAnInheritedApiKey()
    {
        using var t = new TempDir();
        var env = Ctx(t.Path, new() { ["claude_oauth_token"] = "sk-ant-oat01-x" }).Claude().Env;
        Assert.Equal("sk-ant-oat01-x", env["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.True(env.ContainsKey("ANTHROPIC_API_KEY") && env["ANTHROPIC_API_KEY"] == null);
        Assert.True(env.ContainsKey("ANTHROPIC_AUTH_TOKEN") && env["ANTHROPIC_AUTH_TOKEN"] == null);
        env = Ctx(t.Path, new() { ["anthropic_api_key"] = "sk-ant-api03-y" }).Claude().Env;
        Assert.Equal(new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = "sk-ant-api03-y" }, env);
    }

    [Fact]
    public void ProcRunRemovesAnInheritedVariable()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("CS2MMT_TEST_VAR", "inherited");
        var r = Proc.Run(new[] { "sh", "-c", "echo ${CS2MMT_TEST_VAR:-gone} $CS2MMT_SET" },
            extraEnv: new Dictionary<string, string?> { ["CS2MMT_TEST_VAR"] = null, ["CS2MMT_SET"] = "x" });
        Assert.Equal("gone x", r.Stdout.Trim());
    }

    [Fact]
    public void ModPublisherRunsWithRollForwardFromTheModFolder()
    {
        using var t = new TempDir();
        Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", null);
        IReadOnlyDictionary<string, string?>? seenEnv = null;
        string? seenCwd = null;
        Runner fake = (argv, cwd, timeoutS, input, logFile, extraEnv) =>
        {
            seenEnv = extraEnv; seenCwd = cwd;
            return new ProcResult(argv, unchecked((int)0x80008096), "", "", false, 0.1);
        };
        var exe = t["ModPublisher.exe"];
        File.WriteAllText(exe, "");
        var modDir = t["MyMod"];
        var conf = Path.Combine(modDir, "Properties", "PublishConfiguration.xml");
        var r = Publish.RunModPublisher(exe, "Update", conf, t.Path, fake);
        Assert.Equal("Major", seenEnv!["DOTNET_ROLL_FORWARD"]);
        Assert.Equal(Path.GetFullPath(modDir), seenCwd);
        Publish.RunModPublisher(exe, "Update", conf, t.Path, fake, cwd: t["x"]);
        Assert.Equal(t["x"], seenCwd);
        Assert.False(r.Ok);
        Assert.Equal("dotnet_missing", r.Kind);
        Assert.Contains("0x80008096", r.Message);
    }

    [Fact]
    public void GitCommitWithoutConfiguredEmailUsesTheReposLastAuthor()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        // No global or system git identity, like a fresh Windows PC.
        var iso = new Dictionary<string, string?>
        {
            ["HOME"] = t["home"], ["USERPROFILE"] = t["home"], ["GIT_CONFIG_GLOBAL"] = t["no-global"], ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_AUTHOR_EMAIL"] = null, ["GIT_COMMITTER_EMAIL"] = null, ["EMAIL"] = null,
        };
        foreach (var (k, v) in iso) Environment.SetEnvironmentVariable(k, v);
        var repo = t["mod"];
        Directory.CreateDirectory(repo);
        ProcResult G(params string[] a) => Proc.Run(new[] { "git", "-C", repo }.Concat(a).ToList());
        Assert.True(G("init", "-q").Ok);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "1");
        Assert.True(G("add", "a.txt").Ok);
        Assert.True(G("-c", "user.name=Owner", "-c", "user.email=1+owner@users.noreply.github.com", "commit", "-qm", "seed").Ok);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "2");
        new Git(repo, Proc.Run, "Bot (CS2MMT)").Commit("bump", new[] { "a.txt" });
        Assert.Equal("Bot (CS2MMT) <1+owner@users.noreply.github.com>|1+owner@users.noreply.github.com", G("log", "-1", "--format=%an <%ae>|%ce").Stdout.Trim());
        // a configured e-mail still wins
        File.WriteAllText(Path.Combine(repo, "a.txt"), "3");
        new Git(repo, Proc.Run, "Bot", "bot@example.com").Commit("again", new[] { "a.txt" });
        Assert.Equal("bot@example.com", G("log", "-1", "--format=%ae").Stdout.Trim());
        // leftovers of an interrupted job can be stashed without a global identity too
        File.WriteAllText(Path.Combine(repo, "a.txt"), "dirty");
        var g2 = new Git(repo, Proc.Run, "Bot (CS2MMT)");
        Assert.False(g2.IsClean());
        g2.Stash("leftover");
        Assert.True(g2.IsClean());
    }
}
