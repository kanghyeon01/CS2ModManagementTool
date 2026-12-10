using System.Text;

namespace Cs2mmt.Common;

/// <summary>
/// Appends to the agent's log (shared with the resident agent, which writes the same file) and,
/// while a job runs, to that job's own log. Secrets are scrubbed from every line.
/// </summary>
public static class Log
{
    static readonly object Gate = new();
    static string? mainFile;
    static readonly List<string> JobFiles = new();
    static List<string> secrets = new();
    public static bool Console { get; set; }

    public static void Setup(string? file, IEnumerable<string> secretValues, bool console = false)
    {
        lock (Gate)
        {
            mainFile = file;
            secrets = secretValues.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 6).Distinct().ToList();
            Console = console;
            if (file != null) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        }
    }

    public static void AddSecrets(IEnumerable<string> values)
    {
        lock (Gate) secrets = secrets.Concat(values.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 6)).Distinct().ToList();
    }

    public static void AddJobFile(string path) { lock (Gate) JobFiles.Add(path); }
    public static void RemoveJobFile(string path) { lock (Gate) JobFiles.Remove(path); }

    public static string Redact(string text)
    {
        foreach (var s in secrets) text = text.Replace(s, "***");
        return text;
    }

    public static void Info(string name, string message) => Write("INFO", name, message);
    public static void Warn(string name, string message) => Write("WARNING", name, message);
    public static void Error(string name, string message) => Write("ERROR", name, message);

    static void Write(string level, string name, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} {level} cs2mmt.{name}: {Redact(message)}{Environment.NewLine}";
        lock (Gate)
        {
            if (Console) System.Console.Error.Write(line);
            foreach (var f in (mainFile == null ? JobFiles : JobFiles.Prepend(mainFile)).ToList())
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var fs = new FileStream(f, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        var bytes = Encoding.UTF8.GetBytes(line);
                        fs.Write(bytes, 0, bytes.Length);
                        break;
                    }
                    catch (IOException) { Thread.Sleep(20); }
                    catch (UnauthorizedAccessException) { break; }
                }
            }
        }
    }
}
