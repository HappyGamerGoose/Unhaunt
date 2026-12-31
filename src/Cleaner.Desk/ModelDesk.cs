using Cleaner.Agent;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;

namespace Cleaner.Desk;

/// <summary>The agent's full record, in the app's own database.</summary>
public sealed class StoreLog(Store store) : IAgentLog
{
    public long Start(string model, string task) => store.StartAgent(model, task);
    public void Save(long run, StepRecord s) => store.SaveStep(run, s.N, s.CaseId, s.Tool, s.Arguments, s.Result, s.Line);
    public void Close(long run, CaseVerdict v) => store.SaveVerdict(run, v.Place, v);
    public void Finish(long run, long tokens, string state) => store.FinishAgent(run, tokens, state);
    public StepRecord? Step(long run, int n) => store.AgentStepOf(run, n) is { } s ? To(s) : null;
    public IReadOnlyList<StepRecord> StepsOf(long run, string caseId) => [.. store.AgentSteps(run, caseId).Select(To)];
    public IReadOnlyList<CaseVerdict> Earlier(string model) => store.Verdicts<CaseVerdict>(model);
    private static StepRecord To(Store.AgentStep s) => new(s.N, s.CaseId, s.Tool, s.Arguments, s.Result) { Line = s.Line };
}

/// <summary>Connecting a model, testing it, and putting it to work on the last scan.</summary>
public sealed class ModelDesk(Session desk) : IDisposable
{
    private ModelClient? _client;
    private (string Address, string Model, string? Key) _for;

    /// <summary>For tests: how the next client is made.</summary>
    public Func<ModelAddress, string, string?, ModelClient> Make { get; set; } = (a, m, k) => new ModelClient(a, m, k);

    public string LastSent => _client?.LastSent ?? "";
    public bool Ready => desk.Settings.HasModel && ModelAddress.Parse(desk.Settings.Address).Address is not null;

    /// <summary>What was wrong with the answers of a model that did not pass.</summary>
    public string? Why => desk.Store.TestOf(desk.Settings.Address, desk.Settings.Model)?.Why;

    /// <summary>A model is connected and did not fail its test. It may still have to take it.</summary>
    public bool Usable => Ready && Cleared != Clearance.Nothing;

    /// <summary>What the last test allowed, or null when it has to be taken: never taken, 30 days old, or another address or model.</summary>
    public Clearance? Cleared => desk.Store.TestOf(desk.Settings.Address, desk.Settings.Model) is { } t && Enum.TryParse<Clearance>(t.Clearance, out var c) ? c : null;

    /// <summary>Two addresses of one server: a key for the first may also go to the second.</summary>
    public static bool SameServer(string a, string b) => ModelAddress.Parse(a).Address is { } x && ModelAddress.Parse(b).Address is { } y && x.Chat.Scheme == y.Chat.Scheme && x.Chat.Authority.Equals(y.Chat.Authority, StringComparison.OrdinalIgnoreCase);

    private ModelClient Client()
    {
        var s = desk.Settings;
        var key = desk.Traces.Key(s.Address);
        if (_client is not null && _for == (s.Address, s.Model, key)) return _client;
        _client?.Dispose();
        _for = (s.Address, s.Model, key);
        return _client = Make(ModelAddress.Parse(s.Address).Address ?? throw new ModelException("The model's address in Settings is not usable.", true), s.Model, key);
    }

    /// <summary>Saves the three fields. Returns what is wrong with them, or null.</summary>
    public string? Save(string address, string model, string key)
    {
        address = address.Trim();
        model = model.Trim();
        if (ModelAddress.Parse(address).Problem is { } bad) return bad;
        if (model.Length == 0) return "Type the name of the model, the way its server calls it.";
        if (key.Trim().Any(c => c is < '!' or > '~')) return "The API key holds a character that cannot be sent.";
        if (key.Trim().Length > 0) desk.Traces.SaveKey(address, key.Trim());
        else if (desk.Traces.Key(address) is not null) desk.Traces.DropKey();
        desk.Save(desk.Settings with { Address = address, Model = model });
        return null;
    }

    /// <summary>"Checks the connection and tool support, runs the safety test, and says what the model is cleared to do."</summary>
    public async Task<(Clearance Clearance, string Text)> Test(Action<int>? done = null, CancellationToken stop = default)
    {
        var client = Client();
        var r = await SafetyTest.Run(client, desk.World.Now(), done, ModelAddress.Parse(desk.Settings.Address).Address!.OnThisPc ? 1 : 4, stop).ConfigureAwait(false);
        desk.Store.SaveTest(desk.Settings.Address, desk.Settings.Model, new Store.ModelTest(r.Taken, r.Valid, r.TrapsFailed, r.KeepsFailed, r.Clearance.ToString(), r.Why));
        return (r.Clearance, $"{r.InWords}{(r.Clearance != Clearance.Nothing && !client.UsesTools ? " It cannot call tools itself, so it answers in text." : "")} The test used {r.Tokens:N0} tokens.");
    }

    private Redactor Redact() => new(desk.World.System.Folders, [Environment.UserName], Environment.MachineName);

    private AgentRun Begin(IReadOnlyList<Case> cases, string? ask, Action<string>? say, Action<PlanLine>? found, Action<int>? left, Action<int, int>? progress = null)
    {
        if (Cleared is not { } clearance || clearance == Clearance.Nothing) throw new ModelException("This model did not pass its test.", true);
        var scan = desk.Context ?? throw new InvalidOperationException("Scan first.");
        var redact = Redact();
        var local = ModelAddress.Parse(desk.Settings.Address).Address!.OnThisPc;
        var box = new Toolbox(scan, new Gatherer(scan), desk.Items, redact, desk.Last!, local || desk.Settings.SendText, clearance, ask is not null);
        return new AgentRun(new AgentSetup
        {
            Model = Client(), ModelName = $"{desk.Settings.Address} {desk.Settings.Model}", Box = box, Cases = cases, Ask = ask, Log = new StoreLog(desk.Store),
            Instructions = [.. desk.Settings.NeverTouch.Select(f => $"Never touch {redact.Place(f)}."), .. desk.Store.Keeps().Select(k => redact.Kept(k.Place, k.Words))],
            Say = say, Found = found is null ? null : l => { if (desk.Mine()(l) is { } mine) found(mine); }, Left = left, Progress = progress,
        });
    }

    /// <summary>Goes through the large folders of the last scan, then looks into its cases and the folders the model chose.</summary>
    public AgentRun Look(Action<string>? say = null, Action<PlanLine>? found = null, Action<int>? left = null, Action<int, int>? progress = null) => Begin(desk.Last?.Cases ?? [], null, say, found, left, progress);

    /// <summary>One request from the ask bar, on top of the last scan.</summary>
    public AgentRun Ask(string words, Action<string>? say = null, Action<PlanLine>? found = null) => Begin(desk.Last?.Cases ?? [], words, say, found, null);

    public void Dispose() => _client?.Dispose();
}
