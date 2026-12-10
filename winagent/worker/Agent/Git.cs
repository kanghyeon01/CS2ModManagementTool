using System.Text;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed class GitException : Exception
{
    public GitException(string message) : base(message) { }
}

/// <summary>Git operations on the mod repositories (through the git command line).</summary>
public sealed class Git
{
    public readonly string Repo;
    readonly string authorName, authorEmail;
    readonly string? logFile;
    readonly Runner run;
    readonly Action<double> sleep;
    string? fallbackEmail;

    static readonly string[] NeedsIdentity = { "commit", "tag", "merge", "cherry-pick", "rebase", "stash" };
    static readonly Dictionary<string, string?> NoPrompt = new() { ["GIT_TERMINAL_PROMPT"] = "0" };

    public Git(string repo, Runner run, string authorName = "", string authorEmail = "", string? logFile = null, Action<double>? sleep = null)
    {
        Repo = repo;
        this.run = run;
        this.authorName = authorName;
        this.authorEmail = authorEmail;
        this.logFile = logFile;
        this.sleep = sleep ?? (s => Thread.Sleep(TimeSpan.FromSeconds(s)));
    }

    /// <summary>The configured e-mail; otherwise, for commands that write an identity and when git has
    /// no user.email of its own, the e-mail of the repository's latest commit.</summary>
    string Email(string command)
    {
        if (authorEmail != "" || !NeedsIdentity.Contains(command)) return authorEmail;
        if (fallbackEmail == null)
        {
            fallbackEmail = "";
            var r = run(new[] { "git", "-C", Repo, "config", "user.email" }, null, 30, null, logFile);
            if (!(r.Ok && r.Stdout.Trim() != ""))
            {
                r = run(new[] { "git", "-C", Repo, "log", "-1", "--format=%ae" }, null, 30, null, logFile);
                if (r.Ok && r.Stdout.Contains('@')) fallbackEmail = Text.Lines(r.Stdout.Trim())[0];
            }
        }
        return fallbackEmail;
    }

    ProcResult G(string[] args, double timeout = 300, bool check = true, int retries = 0)
    {
        var argv = new List<string> { "git", "-C", Repo };
        if (authorName != "") argv.AddRange(new[] { "-c", "user.name=" + authorName });
        var email = Email(args.Length > 0 ? args[0] : "");
        if (email != "") argv.AddRange(new[] { "-c", "user.email=" + email });
        argv.AddRange(new[] { "-c", "core.autocrlf=false", "-c", "core.quotepath=false" });
        argv.AddRange(args);
        double delay = 2;
        ProcResult r = null!;
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            r = run(argv, null, timeout, null, logFile, NoPrompt);
            if (r.Ok || attempt == retries) break;
            sleep(delay);
            delay *= 2;
        }
        if (check && !r.Ok) throw new GitException($"git {string.Join(" ", args)} failed in {Repo}: {r.Tail(12)}");
        return r;
    }

    ProcResult G(params string[] args) => G(args, 300, true, 0);

    public bool Exists() => Directory.Exists(Path.Combine(Repo, ".git")) || File.Exists(Path.Combine(Repo, ".git"));
    public string Head() => G("rev-parse", "HEAD").Stdout.Trim();
    public string CurrentBranch() => G("rev-parse", "--abbrev-ref", "HEAD").Stdout.Trim();
    public string StatusPorcelain() => G("status", "--porcelain").Stdout;
    public bool IsClean() => StatusPorcelain().Trim() == "";

    public string DiffStaged(string @base)
    {
        G("add", "-A");
        return G("diff", "--cached", "--no-color", "--no-ext-diff", "-U3", @base).Stdout;
    }

    public string DiffStat(string @base)
    {
        G("add", "-A");
        return G("diff", "--cached", "--stat", @base).Stdout;
    }

    public bool IsAncestor(string older, string newer) => G(new[] { "merge-base", "--is-ancestor", older, newer }, check: false).Code == 0;
    public string Rev(string r) => G("rev-parse", r).Stdout.Trim();
    public string RemoteUrl() => G(new[] { "remote", "get-url", "origin" }, check: false).Stdout.Trim();
    public List<string> TagsAt(string r = "HEAD") =>
        G(new[] { "tag", "--points-at", r }, check: false).Stdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();

    public void Clone(string url, string branch)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Repo))!);
        var r = run(new[] { "git", "clone", "--branch", branch, url, Repo }, null, 900, null, logFile, NoPrompt);
        if (!r.Ok) throw new GitException($"git clone {url} failed: {r.Tail(10)}");
    }

    /// <summary>Fetches and fast-forwards branch; refuses to touch a dirty work tree.</summary>
    public string Sync(string branch)
    {
        if (!IsClean()) throw new GitException($"{Repo} has uncommitted changes; leaving it alone:\n{Text.Left(StatusPorcelain(), 800)}");
        Fetch();
        G("checkout", branch);
        G("merge", "--ff-only", "origin/" + branch);
        return Head();
    }

    public void Checkout(string r) => G("checkout", r);
    public void Fetch() => G(new[] { "fetch", "origin", "--prune", "--tags" }, 600, true, 3);
    public void NewBranch(string name, string start = "HEAD") => G("checkout", "-B", name, start);

    public void ResetHard(string r)
    {
        G("reset", "--hard", r);
        G("clean", "-fd");
    }

    public string? Commit(string message, IReadOnlyList<string>? paths = null)
    {
        if (paths is { Count: > 0 }) G(new[] { "add", "--" }.Concat(paths).ToArray());
        else G("add", "-A");
        if (G(new[] { "diff", "--cached", "--quiet" }, check: false).Code == 0) return null;
        var msgFile = Path.Combine(Repo, ".git", "CS2MMT_COMMIT_MSG");
        File.WriteAllText(msgFile, message, new UTF8Encoding(false));
        try { G("commit", "-q", "-F", msgFile); }
        finally { try { File.Delete(msgFile); } catch (Exception) { } }
        return Head();
    }

    public void Stash(string message) => G(new[] { "stash", "push", "-u", "-m", message }, 120, false);

    public void Tag(string name, string message) => G("tag", "-a", name, "-m", message);

    /// <summary>forceWithLease only for the tool's own job branches (a re-run replaces them).</summary>
    public void Push(string refspec, bool setUpstream = false, bool forceWithLease = false)
    {
        var a = new List<string> { "push" };
        if (setUpstream) a.Add("-u");
        if (forceWithLease) a.Add("--force-with-lease");
        a.Add("origin"); a.Add(refspec);
        G(a.ToArray(), 600, true, 4);
    }

    public void PushTag(string name) => G(new[] { "push", "origin", "refs/tags/" + name }, 600, true, 4);

    public void FastForward(string branch, string to)
    {
        G("checkout", branch);
        G("merge", "--ff-only", to);
    }
}
