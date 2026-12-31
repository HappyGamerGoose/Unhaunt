using System.Globalization;
using Cleaner.Core;
using Cleaner.Engine;

namespace Cleaner.Agent;

/// <summary>Where the full record goes. Lines in a request are short; this is what recall and a later run read.</summary>
public interface IAgentLog
{
    long Start(string model, string task);
    void Save(long run, StepRecord step);
    void Close(long run, CaseVerdict verdict);
    void Finish(long run, long tokens, string state);
    StepRecord? Step(long run, int n);
    IReadOnlyList<StepRecord> StepsOf(long run, string caseId);
    /// <summary>What earlier runs of this model decided about places that have not changed since.</summary>
    IReadOnlyList<CaseVerdict> Earlier(string model);
}

public enum EndKind { Finished, Stopped, Offline, Nonsense }

public sealed record AgentEnd(EndKind Kind, string Message, long Tokens, int Steps, int Closed, int StillOpen, string? Answer);

public sealed record AgentSetup
{
    public required IModel Model { get; init; }
    public required string ModelName { get; init; }
    public required Toolbox Box { get; init; }
    public required IReadOnlyList<Case> Cases { get; init; }
    /// <summary>The owner's words in the ask bar, or null for a scan.</summary>
    public string? Ask { get; init; }
    /// <summary>"Never touch ..." and every earlier "keep". Pinned, and enforced by code all the same.</summary>
    public IReadOnlyList<string> Instructions { get; init; } = [];
    public required IAgentLog Log { get; init; }
    public Action<string>? Say { get; init; }
    public Action<PlanLine>? Found { get; init; }
    public Action<int>? Left { get; init; }
    /// <summary>Cases closed, and cases in all.</summary>
    public Action<int, int>? Progress { get; init; }
}

/// <summary>
/// The investigator. In a Smart scan every large folder of the PC is a case of its own, beside what the rules could not
/// explain, so that one check finds all there is to find. It takes one case at a time, with one tool per turn. It can be
/// stopped, or lose its model, at any step. Then <see cref="Run"/> is called again and goes on where it was.
/// </summary>
public sealed class AgentRun
{
    private const string AskCase = "c_0000";
    private readonly AgentSetup _s;
    private readonly Memory _memory;
    private readonly List<Case> _open;
    private readonly HashSet<string> _calls = new(StringComparer.Ordinal);
    private long _run;
    private int _stepsOnCase, _n, _nonsense, _closed;
    private Case? _current;
    private string? _answer;
    /// <summary>Something inside the current folder is staged or asked about, and the rest of it is not decided yet.</summary>
    private bool _parts;
    private IReadOnlyDictionary<string, CaseVerdict>? _earlier;

    /// <summary>Counted for the owner to see. No limit: the cases and the steps of each end a run.</summary>
    public long TokensUsed { get; private set; }

    public AgentRun(AgentSetup setup)
    {
        _s = setup;
        _open = [.. setup.Cases];
        var instructions = setup.Instructions.ToList();
        var system = Prompt.System;
        if (setup.Ask is { } ask)
        {
            instructions.Insert(0, $"The owner asks: {setup.Box.ReadRequest(ask)}");
            system += "\n\nThis time the owner asked for something, and it comes before the cases. list_cases shows the largest folders and what is in the plan already. Stage what fits the request; for that, the reason user_requested is allowed. When you are done, call ask_user without items and put your answer to the owner in \"explain\".";
        }
        _memory = new Memory(system, Tools.All, instructions, setup.Ask is not null);
        setup.Box.Open = () => _open;
        setup.Box.Recall = Recall;
    }

    private string? Recall(string step)
    {
        if (!step.StartsWith("c_", StringComparison.Ordinal))
            return int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && _s.Log.Step(_run, n) is { } r ? $"{r.Number} {r.Tool} {r.Arguments}\n{r.Result}" : null;
        var all = _s.Log.StepsOf(_run, step);
        return all.Count == 0 ? null : string.Join("\n", all.Select(r => $"{r.Number} {r.Tool} {r.Arguments}\n{r.Result}"));
    }

    private AgentEnd End(EndKind kind, string message)
    {
        if (_run != 0) _s.Log.Finish(_run, TokensUsed, kind.ToString());
        return new AgentEnd(kind, message, TokensUsed, _n, _closed, _s.Ask is null ? _open.Count : 0, _answer);
    }

    private void Tell()
    {
        _s.Left?.Invoke(_open.Count);
        _s.Progress?.Invoke(_closed, _closed + _open.Count);
    }

    public async Task<AgentEnd> Run(CancellationToken stop = default)
    {
        if (_run == 0)
        {
            _run = _s.Log.Start(_s.ModelName, _s.Ask is null ? "scan" : "ask");
            if (_s.Ask is null) AddFolders();
        }
        if (_s.Ask is null) Tell();
        string? complaint = null;
        _nonsense = 0;
        while (true)
        {
            if (_s.Ask is not null) { if (_answer is not null) return End(EndKind.Finished, ""); _current = null; }
            else if (_open.Count == 0) return End(EndKind.Finished, "");
            else if (_current is null || !ReferenceEquals(_current, _open[0]))
            {
                // A case that needs no model costs no model, so stopping has to be looked for here too.
                if (stop.IsCancellationRequested) return End(EndKind.Stopped, "You stopped the model.");
                if (!Ready()) continue;
                _current = _open[0];
                (_stepsOnCase, _parts) = (0, false);
                _calls.Clear();
            }

            var request = _memory.Request(Status(complaint));
            ModelReply reply;
            try { reply = await _s.Model.Ask(request, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return End(EndKind.Stopped, "You stopped the model."); }
            catch (ModelException x) { return End(EndKind.Offline, x.Message); }
            TokensUsed += reply.TokensIn + reply.TokensOut;

            var (call, problem) = reply.Problem is { } bad ? (null, bad) : Tools.Check(reply.Tool, reply.Arguments, _s.Ask is not null);
            if (call is null)
            {
                // "Validate every reply, retry once, then leave the item as your call."
                if (complaint is null) { complaint = problem; continue; }
                complaint = null;
                if (++_nonsense >= 3 || _s.Ask is not null) return End(EndKind.Nonsense, "The model does not answer in the form Unhaunt needs.");
                Close(CloseKind.NoAnswer, "The model gave no usable answer.", "");
                continue;
            }
            complaint = null;
            _nonsense = 0;
            Take(call);
            if (stop.IsCancellationRequested) return End(EndKind.Stopped, "You stopped the model.");
        }
    }

    private string Status(string? complaint)
    {
        var text = _s.Ask is not null
            ? $"Now: the owner's request. {Limits.CaseMaxSteps - _stepsOnCase} steps left. Call one tool."
            : $"Now: case {_current!.Id}, {_open.Count} open. {Limits.CaseMaxSteps - _stepsOnCase} of {Limits.CaseMaxSteps} steps left for it.\n{_s.Box.Describe(_current.Item)}\nCall one tool.";
        return complaint is null ? text : $"{text}\n{Prompt.Again(complaint)}";
    }

    private void AddFolders()
    {
        var at = _open.Count;
        _open.AddRange(_s.Box.FolderItems().Select(i => new Case($"c_{++at:0000}", i, i.Area)));
        // The largest first: what is decided about a whole folder can settle what lies in it.
        _open.Sort((a, b) => b.Item.Size.CompareTo(a.Item.Size));
    }

    /// <summary>
    /// Gets the next case ready. A folder from the list is read now. False when nothing is left to ask about it: it is gone,
    /// it lies in what the plan takes already, or an earlier run decided it and nothing has changed since.
    /// </summary>
    private bool Ready()
    {
        var c = _open[0];
        if (c.Item is { Kind: ItemKind.Folder, Fingerprint: "" })
        {
            _s.Say?.Invoke($"Opening {c.Item.Title}");
            if (_s.Box.Settled(c.Item) || Safely(() => _s.Box.OpenFolder(c.Item.Id)) is not { } whole) return Drop(c);
            _open[0] = c = c with { Item = whole };
        }
        else if (_s.Box.Settled(c.Item)) return Drop(c);
        Reuse(c);
        return _open.Count > 0 && ReferenceEquals(_open[0], c);
    }

    private bool Drop(Case c)
    {
        _open.Remove(c);
        _closed++;
        Tell();
        return false;
    }

    /// <summary>
    /// A folder that vanishes or a list that Windows does not give is an answer for the model, not the end of the run.
    /// What Windows said stays here: it may name a path.
    /// </summary>
    private ToolResult Try(ToolCall call) => Safely(() => _s.Box.Run(call)) ?? new ToolResult("This could not be looked at: something on the PC did not answer.");

    private static T? Safely<T>(Func<T?> look) where T : class
    {
        try { return look(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or ArgumentException or FormatException
            or NotSupportedException or System.Runtime.InteropServices.ExternalException or AggregateException) { return null; }
    }

    private void Take(ToolCall call)
    {
        var id = _current?.Id ?? AskCase;
        if (_memory.Learned(call.Learned) is { } last) _s.Log.Save(_run, last);
        _s.Say?.Invoke(Words(call));

        // "A case ends after 12 steps or a repeated call, and becomes your call."
        var repeated = !_calls.Add(call.Key);
        var result = repeated ? new ToolResult("You made this call before. The case is closed.") : Try(call);
        // An answer about some of what is inside a folder says nothing about the rest of it, so its case stays open.
        var inside = !repeated && _s.Ask is null && result.Close is not null && _current!.Item is { Kind: ItemKind.Folder } folder && call.Items.Count > 0 && call.Items.All(i => _s.Box.IsInside(i, folder));
        if (inside) result = result with { Text = result.Text + "\nThe case stays open, because the rest of this folder is not decided. Stage what else can go, then call keep or ask_user for the folder itself." };
        var step = new StepRecord(++_n, id, call.Tool.Name, call.Arguments(), result.Text) { Line = result.Line };
        _memory.Add(step);
        _s.Log.Save(_run, step);
        // While answering a request, staging is progress and does not use up steps.
        if (_s.Ask is null || result.Lines.Count == 0) _stepsOnCase++;
        foreach (var l in result.Lines) _s.Found?.Invoke(l);

        if (_s.Ask is not null)
        {
            if (call.Tool.Name == "ask_user" && call.Items.Count == 0) _answer = call.Explain;
            else if (repeated || _stepsOnCase >= Limits.CaseMaxSteps) _answer = _memory.Closed.Count > 0 || result.Lines.Count > 0 ? "I added what I found to the plan." : "I could not find an answer to that.";
            return;
        }
        if (inside)
        {
            _parts |= result.Lines.Count > 0;
            if (_stepsOnCase >= Limits.CaseMaxSteps) Close(CloseKind.NoAnswer, "The model could not decide.", "");
        }
        else if (result.Close is { } how)
        {
            // Mostly it is the current case. A call about another open case closes that one.
            var mine = call.Items.Count == 0 ? [] : _open.Where(c => call.Items.Contains(c.Item.Id)).ToList();
            if (mine.Count == 0) mine.Add(_current!);
            foreach (var c in mine) Close(how, call.Explain, how is CloseKind.Keep or CloseKind.Ask ? "" : result.Line ?? "", c, call);
        }
        else if (repeated) Close(CloseKind.NoAnswer, "The model went in circles.", "");
        else if (_stepsOnCase >= Limits.CaseMaxSteps) Close(CloseKind.NoAnswer, "The model could not decide.", "");
    }

    private void Close(CloseKind kind, string explain, string staged, Case? which = null, ToolCall? call = null)
    {
        var c = which ?? _current!;
        var title = _s.Box.Title(c.Item);
        var line = kind switch
        {
            CloseKind.Keep => $"{c.Id}  KEEP {title}. {explain}",
            CloseKind.Ask => $"{c.Id}  ASK {title}. {explain}",
            CloseKind.NoAnswer => $"{c.Id}  YOUR CALL {title}. {explain}",
            _ => $"{c.Id}  {staged}, {title}",
        };
        // When parts of the folder are in the plan already, they are what was found. The whole is not asked about on top.
        var parts = _parts && ReferenceEquals(c, _current);
        if (kind == CloseKind.NoAnswer && !parts && Safely(() => _s.Box.Question(c.Item, explain)) is { } question) _s.Found?.Invoke(question);
        // Only a verdict on the case itself can be used again. One about something inside it says nothing about the whole.
        var whole = call?.Items is [var only] && only == c.Item.Id;
        // Without a print it is not used again: a later check has to stage the parts anew.
        var verdict = new CaseVerdict(c.Id, c.Item.Path, parts ? "" : c.Item.Fingerprint, c.Item.Title, c.Area, kind, line, explain, whole ? call!.Tool.Name : null, whole ? call!.Reason : null);
        _memory.Close(verdict);
        _s.Log.Close(_run, verdict);
        _open.Remove(c);
        _closed++;
        Tell();
    }

    /// <summary>A run that was cut short, even by a crash, is not paid for twice. The checks run again on every staged item.</summary>
    private void Reuse(Case c)
    {
        _earlier ??= _s.Log.Earlier(_s.ModelName).GroupBy(v => v.Place, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        if (!_earlier.TryGetValue(c.Item.Path, out var v) || v.Print != c.Item.Fingerprint || v.Print.Length == 0) return;
        (_current, _parts) = (c, false);
        if (v.Kind == CloseKind.Keep) Close(CloseKind.Keep, v.Explain, "", c);
        else if (v.Kind == CloseKind.Ask) { if (Safely(() => _s.Box.Question(c.Item, v.Explain)) is { } q) _s.Found?.Invoke(q); Close(CloseKind.Ask, v.Explain, "", c); }
        else if (v is { Tool: { } tool, Reason: { } reason } && v.Kind is CloseKind.Staged or CloseKind.YourCall)
        {
            var call = new ToolCall { Tool = Tools.Get(tool), Items = [c.Item.Id], Reason = reason, Explain = v.Explain, Learned = "Decided in an earlier run." };
            var r = Try(call);
            foreach (var l in r.Lines) _s.Found?.Invoke(l);
            Close(r.Close ?? CloseKind.Blocked, v.Explain, r.Line ?? "", c, call);
        }
        _current = null;
    }

    /// <summary>"Checking who owns TslGame": the step in plain words, for the owner's screen.</summary>
    private string Words(ToolCall call)
    {
        var item = call.Items.Count > 0 ? _s.Box.TitleOf(call.Items[0]) : _current?.Item.Title ?? "your request";
        return call.Tool.Name switch
        {
            "list_cases" => "Choosing what to look at", "look_inside" => $"Looking inside {item}", "identify" => $"Checking who owns {item}", "find_links" => $"Checking what uses {item}",
            "installed_apps" => $"Searching your apps for {call.Query}", "read_text" => $"Reading {item}", "recall" => "Going back to an earlier step",
            "keep" => $"Keeping {item}", "ask_user" => call.Items.Count == 0 ? "Writing the answer" : $"Leaving {item} to you", _ => $"Checking whether {item} can go",
        };
    }
}
