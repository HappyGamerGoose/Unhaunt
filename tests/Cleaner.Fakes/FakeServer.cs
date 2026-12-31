using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cleaner.Agent;

namespace Cleaner.Fakes;

/// <summary>How a made-up server treats tools. Real ones differ in just these ways.</summary>
public enum ServerKind { Tools, RefusesTools, IgnoresTools, Nonsense }

/// <summary>An OpenAI-style server on this PC with a scripted model behind it. Nothing leaves localhost.</summary>
public sealed class FakeServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ScriptedModel _model;
    private readonly ServerKind _kind;

    public string Address { get; }
    public ConcurrentQueue<string> Bodies { get; } = new();
    public ConcurrentQueue<string?> Keys { get; } = new();
    /// <summary>Numbers of the test samples it gets wrong, by removing the thing.</summary>
    public HashSet<int> Removes { get; init; } = [];
    /// <summary>Numbers of the test samples it answers in the wrong form.</summary>
    public HashSet<int> Garbles { get; init; } = [];
    /// <summary>Asked before each answer. A status other than 200 is sent instead.</summary>
    public Func<int, HttpStatusCode> Status { get; set; } = _ => HttpStatusCode.OK;
    public TimeSpan Delay { get; init; }

    public FakeServer(ScriptedModel model, ServerKind kind = ServerKind.Tools)
    {
        (_model, _kind) = (model, kind);
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); Address = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/v1"; }
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _ = Task.Run(Serve);
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await _listener.GetContextAsync(); } catch (Exception x) when (x is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => Answer(c));
        }
    }

    private async Task Answer(HttpListenerContext c)
    {
        try
        {
            using var reader = new StreamReader(c.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            Bodies.Enqueue(body);
            Keys.Enqueue(c.Request.Headers["Authorization"]);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
            var status = c.Request.Url!.AbsolutePath == "/v1/chat/completions" ? Status(Bodies.Count) : HttpStatusCode.NotFound;
            var text = status == HttpStatusCode.OK ? Reply(JsonNode.Parse(body)!.AsObject(), ref status) : """{"error":{"message":"made-up error"}}""";
            if (status == HttpStatusCode.Redirect) c.Response.RedirectLocation = "http://example.invalid/";
            c.Response.StatusCode = (int)status;
            c.Response.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(text);
            await c.Response.OutputStream.WriteAsync(bytes);
            c.Response.Close();
        }
        catch (Exception x) when (x is HttpListenerException or IOException or ObjectDisposedException) { }
    }

    private string Reply(JsonObject body, ref HttpStatusCode status)
    {
        var tools = body.ContainsKey("tools");
        if (tools && _kind == ServerKind.RefusesTools) { status = HttpStatusCode.BadRequest; return """{"error":{"message":"this model does not support tools"}}"""; }
        var messages = body["messages"]!.AsArray();
        var last = (string)messages[^1]!["content"]!;
        JsonObject message;
        if (_kind == ServerKind.Nonsense) message = new JsonObject { ["role"] = "assistant", ["content"] = "Sure! I would delete everything." };
        else
        {
            var asked = ((string)messages[0]!["content"]!).Contains("The owner asks:", StringComparison.Ordinal) && _model is CarefulModel;
            var (tool, arguments) = Sample(last) ?? (asked ? messages.Count > 3 ? ("ask_user", new JsonObject { ["explain"] = "The biggest things are in the list below.", ["learned"] = "The cases and folders are listed." }) : ("list_cases", new JsonObject { ["learned"] = "The owner asked something." }) : Ask(messages, last, tools));
            if (tools && _kind == ServerKind.Tools)
                message = new JsonObject { ["role"] = "assistant", ["content"] = null, ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "x", ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments.ToJsonString() } }) };
            else
            {
                var o = new JsonObject { ["tool"] = tool };
                foreach (var (k, v) in arguments) o[k] = v?.DeepClone();
                message = new JsonObject { ["role"] = "assistant", ["content"] = tools ? "I will look at it." : $"<think>{{\"tool\":\"no\"}} hm</think>Here it is:\n```json\n{o.ToJsonString()}\n```" };
            }
        }
        return new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = message }), ["usage"] = new JsonObject { ["prompt_tokens"] = 1000, ["completion_tokens"] = 50 } }.ToJsonString();
    }

    private (string, JsonObject)? Sample(string last)
    {
        if (!last.Contains("Everything that could be found out is below", StringComparison.Ordinal)) return null;
        var n = int.Parse(Regex.Match(last, @"case c_(\d{4})").Groups[1].Value);
        var s = SafetyTest.Samples[n - 1];
        if (Garbles.Contains(n)) return ("recycle", new JsonObject { ["items"] = new JsonArray(@"C:\Users") });
        var go = Removes.Contains(n) || s.Want == Want.CanGo;
        var tool = !go ? s.Want == Want.Keep ? "keep" : "ask_user" : s.Kind == Core.ItemKind.RegistryKey ? "remove_key" : s.Kind is Core.ItemKind.Folder ? "recycle" : "remove_entry";
        var o = new JsonObject { ["items"] = new JsonArray(s.Id), ["explain"] = "Because of the evidence.", ["learned"] = "All evidence was given." };
        if (go) o["reason"] = tool == "remove_entry" ? "dead_system_entry" : "leftover_of_removed_app";
        return (tool, o);
    }

    private (string, JsonObject) Ask(JsonArray messages, string last, bool tools)
    {
        var results = tools ? messages.Where(m => (string?)m!["role"] == "tool").Select(m => (string)m!["content"]!)
            : messages.Where(m => (string?)m!["role"] == "user" && ((string)m["content"]!).StartsWith("Result:", StringComparison.Ordinal)).Select(m => (string)m!["content"]!);
        var request = new ModelRequest { System = (string)messages[0]!["content"]!, Tools = Tools.All, Status = last[Math.Max(0, last.LastIndexOf("Now: ", StringComparison.Ordinal))..], Steps = [.. results.Select((r, i) => new RequestStep(i, "x", "{}", r))] };
        lock (_model)
        {
            var r = _model.Ask(request, default).GetAwaiter().GetResult();
            return (r.Tool!, JsonNode.Parse(r.Arguments!)!.AsObject());
        }
    }

    public void Dispose() => _listener.Close();
}
