using System.Diagnostics;
using System.Text;

namespace Cs2mmt.Common;

public sealed record ProcResult(IReadOnlyList<string> Argv, int Code, string Stdout, string Stderr, bool TimedOut, double DurationS)
{
    public bool Ok => Code == 0 && !TimedOut;

    public string Tail(int n = 40)
    {
        var all = Stdout + (Stderr != "" ? "\n" + Stderr : "");
        var lines = all.Replace("\r\n", "\n").Split('\n');
        // Python's splitlines drops a trailing empty line.
        var list = lines.ToList();
        if (list.Count > 0 && list[^1] == "") list.RemoveAt(list.Count - 1);
        return string.Join("\n", list.Skip(Math.Max(0, list.Count - n)));
    }
}

public delegate ProcResult Runner(IReadOnlyList<string> argv, string? cwd = null, double? timeoutS = null, string? input = null,
    string? logFile = null, IReadOnlyDictionary<string, string?>? extraEnv = null);

/// <summary>Runs external programs without a console window, with a timeout that also stops their children.</summary>
public static class Proc
{
    public static ProcResult Run(IReadOnlyList<string> argv, string? cwd = null, double? timeoutS = null, string? input = null,
        string? logFile = null, IReadOnlyDictionary<string, string?>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        if (cwd != null) psi.WorkingDirectory = cwd;
        if (extraEnv != null)
            foreach (var (k, v) in extraEnv)
            {
                if (v == null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }
        var sw = Stopwatch.StartNew();
        var outSb = new StringBuilder();
        var errSb = new StringBuilder();
        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new InvalidOperationException("no process");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is DirectoryNotFoundException)
        {
            return new ProcResult(argv.ToList(), 127, "", "not found: " + e.Message, false, 0);
        }
        bool timedOut = false;
        using (p)
        {
            var outTask = p.StandardOutput.BaseStream.CopyToAsync(new SbStream(outSb));
            var errTask = p.StandardError.BaseStream.CopyToAsync(new SbStream(errSb));
            try
            {
                if (input != null) p.StandardInput.Write(input);
                p.StandardInput.Close();
            }
            catch (IOException) { }
            int ms = timeoutS.HasValue ? (int)Math.Min(int.MaxValue, Math.Max(0, timeoutS.Value * 1000)) : -1;
            if (!p.WaitForExit(ms))
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                p.WaitForExit(30000);
            }
            try { Task.WaitAll(new Task[] { outTask, errTask }, 30000); } catch (AggregateException) { }
            int code;
            try { code = p.HasExited ? p.ExitCode : -1; } catch (InvalidOperationException) { code = -1; }
            string stdout, stderr;
            lock (outSb) stdout = outSb.ToString();
            lock (errSb) stderr = errSb.ToString();
            var res = new ProcResult(argv.ToList(), code, stdout, stderr, timedOut, sw.Elapsed.TotalSeconds);
            if (logFile != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logFile))!);
                    var sb = new StringBuilder();
                    sb.Append("\n$ ").Append(string.Join(" ", argv)).Append('\n');
                    sb.Append(res.Stdout);
                    if (res.Stderr != "") sb.Append("\n[stderr]\n").Append(res.Stderr);
                    sb.Append($"\n[exit {code}{(timedOut ? ", timed out" : "")}, {res.DurationS:0.0}s]\n");
                    File.AppendAllText(logFile, Log.Redact(sb.ToString()), new UTF8Encoding(false));
                }
                catch (IOException e) { Log.Warn("proc", $"could not write {logFile}: {e.Message}"); }
            }
            return res;
        }
    }

    /// <summary>Collects bytes as UTF-8 text (invalid sequences replaced), so large outputs never block the pipe.</summary>
    sealed class SbStream : Stream
    {
        readonly StringBuilder sb;
        readonly Decoder dec = new UTF8Encoding(false, false).GetDecoder();
        public SbStream(StringBuilder sb) { this.sb = sb; }
        public override void Write(byte[] buffer, int offset, int count)
        {
            var chars = new char[dec.GetCharCount(buffer, offset, count)];
            int n = dec.GetChars(buffer, offset, count, chars, 0);
            lock (sb) sb.Append(chars, 0, n);
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
