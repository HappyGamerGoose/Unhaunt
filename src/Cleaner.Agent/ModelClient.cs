using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cleaner.Agent;

/// <summary>What the user is told when the model cannot be used. One plain sentence.</summary>
public sealed class ModelException(string message, bool settings = false) : Exception(message)
{
    /// <summary>True when trying again will not help until Settings change.</summary>
    public bool Settings { get; } = settings;
}

/// <summary>Either a tool call or what was wrong with the reply.</summary>
public sealed record ModelReply(string? Tool, string? Arguments, string? Problem, int TokensIn, int TokensOut);

public interface IModel
{
    Task<ModelReply> Ask(ModelRequest request, CancellationToken stop);
}

/// <summary>The address of an OpenAI-style server.</summary>
public sealed record ModelAddress(Uri Chat, bool OnThisPc)
{
    public static (ModelAddress? Address, string? Problem) Parse(string? text)
    {
        var s = (text ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) return (null, "Type the address of the model, for example http://localhost:11434/v1.");
        if (!s.Contains("://", StringComparison.Ordinal)) s = (s.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || s.StartsWith("127.", StringComparison.Ordinal) ? "http://" : "https://") + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return (null, "This is not a web address.");
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return (null, "Leave names, passwords and everything after a question mark out of the address. The key has its own field.");
        if (u.Scheme == "http" && !u.IsLoopback) return (null, "A model that is not on this PC needs an address that starts with https.");
        var path = u.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) path += "/chat/completions";
        return (new ModelAddress(new UriBuilder(u) { Path = path }.Uri, u.IsLoopback), null);
    }
}

/// <summary>
/// Talks to any OpenAI-style chat server. If the model cannot call tools, it is asked for the same JSON as text.
/// The key goes to this one address only: redirects are not followed.
/// </summary>
public sealed partial class ModelClient : IModel, IDisposable
{
    private enum Way { MustCall, Tools, Text }

    private readonly HttpClient _http;
    private readonly ModelAddress _address;
    private readonly string _model;
    private readonly string? _key;
    private Way _way;
    private bool _calledTools;

    /// <summary>The last request, word for word, for "See what is sent".</summary>
    public string LastSent { get; private set; } = "";
    public string Host => _address.Chat.Host;
    public bool UsesTools => _way != Way.Text;
    /// <summary>How long to wait before the first and second new try when a server is busy.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    public ModelClient(ModelAddress address, string model, string? key, HttpMessageHandler? handler = null)
    {
        (_address, _model, _key) = (address, model, string.IsNullOrWhiteSpace(key) ? null : key.Trim());
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        if (_key is not null) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _key);
    }

    public async Task<ModelReply> Ask(ModelRequest request, CancellationToken stop)
    {
        while (true)
        {
            var way = _way;
            var (status, body) = await Send(Body(request, way), stop).ConfigureAwait(false);
            if (status == HttpStatusCode.OK)
            {
                var reply = Read(body, way, request);
                // Some servers accept the tools and then ignore them.
                if (reply.Problem is not null && way != Way.Text && !_calledTools && _way == way) _way = Way.Text;
                if (reply.Problem is null && way != Way.Text) _calledTools = true;
                return reply;
            }
            // A server that does not know "tools" or one of the options says so with a 400. Then it gets a simpler request.
            var said = Said(body);
            if (way != Way.Text && !(_calledTools && way == Way.Tools) && (status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented
                || (status is HttpStatusCode.InternalServerError or HttpStatusCode.NotFound && said.Contains("tool", StringComparison.OrdinalIgnoreCase))))
            {
                _way = way + 1;
                continue;
            }
            throw Failure(status, said);
        }
    }

    private async Task<(HttpStatusCode, string)> Send(string body, CancellationToken stop)
    {
        LastSent = body;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var r = await _http.PostAsync(_address.Chat, content, stop).ConfigureAwait(false);
                var text = await r.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
                if (attempt < 2 && (r.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout || (int)r.StatusCode == 529))
                {
                    var wait = r.Headers.RetryAfter?.Delta ?? Pause * (attempt * 4 + 1);
                    await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, stop).ConfigureAwait(false);
                    continue;
                }
                return (r.StatusCode, text);
            }
            // The server hung up in the middle. In a check of an hour that happens, and asking again is all it takes.
            catch (HttpRequestException x) when (attempt < 2 && x.HttpRequestError == HttpRequestError.ResponseEnded) { await Task.Delay(Pause, stop).ConfigureAwait(false); }
            catch (HttpRequestException x) { throw new ModelException(Unreachable(x)); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new ModelException("The model did not answer within 5 minutes."); }
        }
    }

    private string Unreachable(HttpRequestException x) => x.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => $"{Host} could not be found. Check the address and your connection.",
        HttpRequestError.SecureConnectionError => $"The secure connection to {Host} failed.",
        HttpRequestError.ConfigurationLimitExceeded => "The answer was too long.",
        _ => _address.OnThisPc ? "No model is running at this address. Start it, then try again." : $"{Host} could not be reached.",
    };

    private ModelException Failure(HttpStatusCode status, string said)
    {
        var more = said.Length > 0 ? $" It said: {said}" : "";
        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ModelException($"{Host} did not accept the key.{more}", true),
            HttpStatusCode.PaymentRequired => new ModelException($"{Host} asks for payment.{more}", true),
            HttpStatusCode.NotFound => new ModelException($"{Host} does not know this address or the model {_model}.{more}", true),
            HttpStatusCode.TooManyRequests => new ModelException($"{Host} is busy or your limit there is used up.{more}"),
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => new ModelException($"{Host} points to another address. Unhaunt does not follow it. Enter that address yourself if you trust it.", true),
            _ => new ModelException($"{Host} answered with error {(int)status}.{more}"),
        };
    }

    /// <summary>The server's own words, short, on one line and without the key.</summary>
    private string Said(string body)
    {
        string text;
        try
        {
            using var d = JsonDocument.Parse(body);
            var e = d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("error", out var x) ? x : d.RootElement;
            text = e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
        }
        catch (JsonException) { text = ""; }
        text = Tools.OneLine(text);
        if (_key is not null) text = text.Replace(_key, "(key)", StringComparison.Ordinal);
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    // ---- What is sent -------------------------------------------------------------------------------------------

    private string Body(ModelRequest r, Way way)
    {
        var messages = new JsonArray();
        void Say(string role, string text) => messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
        var asText = way == Way.Text;
        Say("system", asText ? r.System + Prompt.AsText(r.Tools) : r.System);
        // Strict servers want user and assistant to take turns, so in text form a result and what follows it are one message.
        var pending = r.Lines;
        foreach (var s in r.Steps)
        {
            if (asText)
            {
                Say("user", pending.Length > 0 ? pending : "Go on.");
                var o = JsonNode.Parse(s.Arguments)!.AsObject();
                var call = new JsonObject { ["tool"] = s.Tool };
                foreach (var (k, v) in o) call[k] = v?.DeepClone();
                Say("assistant", call.ToJsonString(Tools.Json));
                pending = "Result:\n" + s.Result;
            }
            else
            {
                if (pending.Length > 0 || messages.Count == 1) Say("user", pending.Length > 0 ? pending : "Go on.");
                pending = "";
                var id = $"call{s.N:00000}"[^9..];
                messages.Add(new JsonObject
                {
                    ["role"] = "assistant", ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = s.Tool, ["arguments"] = s.Arguments } }),
                });
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = s.Result });
            }
        }
        Say("user", pending.Length > 0 ? pending + "\n\n" + r.Status : r.Status);

        var body = new JsonObject { ["model"] = _model, ["messages"] = messages, ["stream"] = false };
        if (!asText)
        {
            body["tools"] = new JsonArray([.. r.Tools.Select(t => (JsonNode)new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.About, ["parameters"] = t.Schema(r.Asked) } })]);
            if (way == Way.MustCall) { body["tool_choice"] = "required"; body["parallel_tool_calls"] = false; }
        }
        return body.ToJsonString(Tools.Json);
    }

    // ---- What comes back ----------------------------------------------------------------------------------------

    [GeneratedRegex(@"<think(?:ing)?>.*?</think(?:ing)?>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)] private static partial Regex Thoughts();

    private static ModelReply Read(string body, Way way, ModelRequest request)
    {
        int tokensIn = request.Estimate, tokensOut = Tokens.Of(body.Length > 40_000 ? body[..40_000] : body) / 2;
        ModelReply Bad(string why) => new(null, null, why, tokensIn, tokensOut);
        try
        {
            using var d = JsonDocument.Parse(body);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Bad("The reply was not understood.");
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                if (u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pn) && pn > 0) tokensIn = pn;
                if (u.TryGetProperty("completion_tokens", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var cn) && cn >= 0) tokensOut = cn;
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
                || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return Bad("The reply was empty.");
            if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0)
            {
                if (calls.GetArrayLength() > 1) return Bad("Call exactly one tool, not several.");
                if (!calls[0].TryGetProperty("function", out var f) || f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return Bad("The tool call has no name.");
                var arguments = !f.TryGetProperty("arguments", out var a) ? "{}" : a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText();
                return new ModelReply(name.GetString(), arguments, null, tokensIn, tokensOut);
            }
            var text = !message.TryGetProperty("content", out var content) ? "" : content.ValueKind switch
            {
                JsonValueKind.String => content.GetString()!,
                JsonValueKind.Array => string.Concat(content.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "")),
                _ => "",
            };
            return FromText(text) is { } found ? new ModelReply(found.Tool, found.Arguments, null, tokensIn, tokensOut) : Bad(way == Way.Text ? "Reply with one JSON object that has a \"tool\" field, and nothing else." : "Call a tool. Text alone does nothing.");
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException) { return Bad("The reply was not understood."); }
    }

    /// <summary>The one JSON object with a "tool" field in a text. Two of them are as bad as none.</summary>
    public static (string Tool, string Arguments)? FromText(string text)
    {
        // One call is a few thousand characters. A server that sends far more must not keep the app busy for hours.
        if (text.Length > 1_000_000) return null;
        var s = Thoughts().Replace(text, "");
        if (s.Length > 200_000) return null;
        var bytes = Encoding.UTF8.GetBytes(s);
        (string, string)? found = null;
        for (var i = Array.IndexOf(bytes, (byte)'{'); i >= 0; i = Array.IndexOf(bytes, (byte)'{', i))
        {
            var reader = new Utf8JsonReader(bytes.AsSpan(i), new JsonReaderOptions { MaxDepth = 16 });
            JsonNode? node;
            try { node = JsonNode.Parse(ref reader); }
            catch (Exception x) when (x is JsonException or ArgumentException) { i++; continue; }
            i += (int)reader.BytesConsumed;
            try
            {
                if (node is not JsonObject o || o["tool"] is not JsonValue v || !v.TryGetValue<string>(out var tool)) continue;
                o.Remove("tool");
                if (found is not null) return null;
                found = (tool, o.ToJsonString(Tools.Json));
            }
            catch (ArgumentException) { return null; } // the same field twice
        }
        return found;
    }

    public void Dispose() => _http.Dispose();
}
