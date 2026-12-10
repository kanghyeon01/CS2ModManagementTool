using System.Text;
using System.Text.Json.Nodes;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

/// <summary>The agent's own small memory (work/agent-state.json): finished work keys, handled reports, sessions.</summary>
public sealed class AgentState
{
    readonly string path;
    public JsonObject Data;

    public AgentState(string path)
    {
        this.path = path;
        Data = new JsonObject { ["done"] = new JsonObject(), ["seen_items"] = new JsonObject(), ["sessions"] = new JsonObject(), ["builds_tested"] = new JsonObject() };
        if (!File.Exists(path)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject loaded)
                foreach (var (k, v) in loaded.ToList()) Data[k] = v?.DeepClone();
        }
        catch (Exception)
        {
            try { File.Move(path, Path.ChangeExtension(path, ".broken-" + (long)Text.Now()), true); } catch (Exception) { }
        }
        foreach (var k in new[] { "done", "seen_items", "sessions", "builds_tested" })
            if (Data[k] is not JsonObject) Data[k] = new JsonObject();
    }

    JsonObject Sec(string k) => (JsonObject)Data[k]!;

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = Path.ChangeExtension(path, ".tmp");
        File.WriteAllText(tmp, Data.ToJsonString(Text.JsonIndented), new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    static void Trim(JsonObject o, int keep, Func<JsonNode?, double> at)
    {
        if (o.Count <= keep) return;
        foreach (var k in o.OrderBy(kv => at(kv.Value)).Take(o.Count - keep).Select(kv => kv.Key).ToList()) o.Remove(k);
    }

    public void MarkDone(string workKey, string state, string summary = "")
    {
        Sec("done")[workKey] = new JsonObject { ["state"] = state, ["at"] = Text.Now(), ["summary"] = Text.Left(summary, 2000) };
        Trim(Sec("done"), 500, v => Text.Num(v, "at"));
        Save();
    }

    public JsonObject? Done(string workKey) =>
        Sec("done")[workKey] is JsonObject e && Text.Str(e, "state") == "succeeded" ? e : null;

    /// <summary>A successful game_update for this build or a later one, if any.</summary>
    public string? GameUpdateCovered(string? build)
    {
        if (string.IsNullOrEmpty(build) || !build.All(char.IsAsciiDigit)) return null;
        var b = decimal.Parse(build);
        foreach (var (key, entry) in Sec("done"))
        {
            if (Text.Str(entry, "state") != "succeeded" || !key.StartsWith("game_update:")) continue;
            var other = key.Split(':', 2)[1];
            if (other.Length > 0 && other.All(char.IsAsciiDigit) && decimal.Parse(other) >= b) return key;
        }
        return null;
    }

    public List<string> Unseen(IEnumerable<string> ids) => ids.Where(i => !Sec("seen_items").ContainsKey(i)).ToList();

    public void MarkSeen(IEnumerable<string> ids)
    {
        var now = Text.Now();
        foreach (var i in ids) Sec("seen_items")[i] = now;
        Trim(Sec("seen_items"), 3000, v => v?.GetValue<double>() ?? 0);
        Save();
    }

    public string? SessionFor(string name) => Text.Str(Sec("sessions"), name);

    public void SetSession(string name, string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Sec("sessions")[name] = id;
        Save();
    }

    public void SetTested(string modId, string build, string version)
    {
        Sec("builds_tested")[modId] = new JsonObject { ["build"] = build, ["version"] = version, ["at"] = Text.Now() };
        Save();
    }

    public JsonObject? Tested(string modId) => Sec("builds_tested")[modId] as JsonObject;
}
