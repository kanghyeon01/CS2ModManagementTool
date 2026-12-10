using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Cs2mmt.Common;

namespace Cs2mmt.Agent;

public sealed record ControllerRef(string Id, string Url);

public sealed class ClaimedJob
{
    public ControllerRef Controller { get; }
    public JsonObject Job { get; }
    public bool Resumed { get; }

    public ClaimedJob(ControllerRef controller, JsonObject job, bool resumed)
    {
        Controller = controller;
        Job = job;
        Resumed = resumed;
    }

    public string Id => Text.Str(Job, "id") ?? "";
    public string Kind => Text.Str(Job, "kind") ?? "";
    public JsonObject Payload => Job["payload"] as JsonObject ?? new JsonObject();
    public string WorkKey
    {
        get
        {
            var k = Text.Str(Payload, "work_key");
            return string.IsNullOrEmpty(k) ? Id : k;
        }
    }
}

/// <summary>
/// Talking to one or more controllers. With a redundant pair the work stays unique by work_key:
/// the same game update queued on both is run once, and both are told it is done. Every call is
/// best effort per controller; one being down never blocks the other.
/// </summary>
public sealed class Controllers
{
    public IReadOnlyList<ControllerRef> Refs { get; }
    readonly string token;
    readonly HttpClient http;
    readonly int retries;
    readonly Action<double> sleep;

    public Controllers(IReadOnlyList<ControllerRef> refs, string token, int retries = 2, double timeoutS = 20, Action<double>? sleep = null)
    {
        if (refs.Count == 0) throw new ArgumentException("no controllers configured");
        Refs = refs;
        this.token = token;
        this.retries = retries;
        this.sleep = sleep ?? (s => Thread.Sleep(TimeSpan.FromSeconds(s)));
        http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(timeoutS) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CS2ModManagementTool-worker/1.0");
    }

    (int status, JsonObject body) Send(HttpMethod method, ControllerRef r, string path, JsonNode? body = null, string query = "")
    {
        var url = r.Url.TrimEnd('/') + path + query;
        Exception? last = null;
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(method, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body != null) req.Content = new StringContent(Text.Json(body), Encoding.UTF8, "application/json");
                using var resp = http.Send(req);
                int status = (int)resp.StatusCode;
                if ((status == 429 || status >= 500) && attempt < retries)
                {
                    sleep(2.0 * Math.Pow(2, attempt));
                    continue;
                }
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                JsonObject obj;
                try { obj = JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
                catch (System.Text.Json.JsonException) { obj = new JsonObject(); }
                return (status, obj);
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is IOException)
            {
                last = e;
                if (attempt < retries) sleep(2.0 * Math.Pow(2, attempt));
            }
        }
        throw new HttpRequestException($"{method} {url} failed: {last?.Message}");
    }

    public List<ControllerRef> Reachable()
    {
        var o = new List<ControllerRef>();
        foreach (var r in Refs)
        {
            try
            {
                if (Send(HttpMethod.Get, r, "/api/v1/health").status == 200) o.Add(r);
            }
            catch (Exception e) { Log.Info("client", $"controller {r.Id} unreachable: {e.Message}"); }
        }
        return o;
    }

    /// <summary>Returns true when the owner asked to cancel the job.</summary>
    public bool Heartbeat(ClaimedJob c, string stage, string message = "")
    {
        try
        {
            var (status, data) = Send(HttpMethod.Post, c.Controller, $"/api/v1/jobs/{c.Id}/heartbeat",
                new JsonObject { ["stage"] = stage, ["message"] = Text.Left(message, 900) });
            return status == 200 && Text.Truthy(data, "cancel");
        }
        catch (Exception e)
        {
            Log.Info("client", "heartbeat: " + e.Message);
            return false;
        }
    }

    public void Complete(ClaimedJob c, string state, JsonObject result, string summary)
    {
        try
        {
            Send(HttpMethod.Post, c.Controller, $"/api/v1/jobs/{c.Id}/complete",
                new JsonObject { ["state"] = state, ["result"] = result.DeepClone(), ["summary"] = summary });
        }
        catch (Exception e) { Log.Warn("client", $"complete on {c.Controller.Id}: {e.Message}"); }
        if (Text.Truthy(result, "retry")) return; // queued again for later; other controllers keep their copies too
        BroadcastDone(c.WorkKey, state, summary, null, c.Controller.Id);
    }

    public void BroadcastDone(string workKey, string state, string summary = "", string? exclude = null, string via = "")
    {
        foreach (var r in Refs)
        {
            if (exclude != null && r.Id == exclude) continue;
            try
            {
                Send(HttpMethod.Post, r, "/api/v1/dedupe/complete",
                    new JsonObject { ["key"] = workKey, ["state"] = state, ["summary"] = summary, ["via"] = via });
            }
            catch (Exception e) { Log.Info("client", $"dedupe/complete on {r.Id}: {e.Message}"); }
        }
    }

    /// <summary>Sends the same approval (same id) to every controller; returns how many got it.</summary>
    public int RequestApproval(JsonObject approval)
    {
        int ok = 0;
        foreach (var r in Refs)
        {
            try
            {
                if (Send(HttpMethod.Post, r, "/api/v1/approvals", approval.DeepClone()).status == 200) ok++;
            }
            catch (Exception e) { Log.Info("client", $"approval to {r.Id}: {e.Message}"); }
        }
        return ok;
    }

    /// <summary>'rejected' if any controller says so, else 'approved' if any does, else the first state seen.</summary>
    public string ApprovalState(string approvalId)
    {
        var states = new List<string>();
        foreach (var r in Refs)
        {
            try
            {
                var (status, data) = Send(HttpMethod.Get, r, "/api/v1/approvals/" + Uri.EscapeDataString(approvalId));
                if (status == 200 && data["approval"] is JsonObject a) states.Add(Text.Str(a, "state") ?? "");
            }
            catch (Exception) { }
        }
        if (states.Contains("rejected")) return "rejected";
        if (states.Contains("approved")) return "approved";
        return states.Count > 0 ? states[0] : "unknown";
    }

    public void Notify(string text, string level = "info")
    {
        foreach (var r in Refs)
        {
            try
            {
                if (Send(HttpMethod.Post, r, "/api/v1/notify", new JsonObject { ["text"] = text, ["level"] = level }).status == 200)
                    return; // the controllers decide among themselves who speaks; one copy is enough
            }
            catch (Exception e) { Log.Info("client", $"notify via {r.Id}: {e.Message}"); }
        }
    }
}
