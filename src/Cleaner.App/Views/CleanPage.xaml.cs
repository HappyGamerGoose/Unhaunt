using Cleaner.Agent;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Desk;
using Cleaner.Engine;
using Cleaner.Executor;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Cleaner.App.Views;

/// <summary>One button, one plan, one ask bar. The four views take turns in the middle.</summary>
public sealed partial class CleanPage : UserControl, IShown
{
    private readonly StartView _start = new();
    private readonly BusyView _busy = new();
    private readonly PlanView _plan = new();
    private readonly ResultView _result = new();
    private bool _working;
    private static Session S => Shell.Session;

    public CleanPage()
    {
        InitializeComponent();
        _start.Chosen += Scan;
        _start.ConnectAi += () => Shell.Window.ConnectAi();
        _plan.Again += ShowStart;
        _plan.Clean += Clean;
        _plan.LookFurther += LookFurther;
        _plan.StopAgent += () => _agentStop?.Cancel();
        _result.Done += ShowStart;
        _plan.Agent(null);
        if (S.Interrupted.Count > 0)
            Tell("The last clean was interrupted", $"{Words.Count(S.Interrupted.Count, "step was", "steps were")} checked against the disk. Nothing was deleted afterwards. History shows each one.", InfoBarSeverity.Warning);
        else if (S.Store.Damaged is { } old)
            Tell("The history starts anew", $"Unhaunt could not read its notes any more and began new ones. The old file is kept: {old}", InfoBarSeverity.Warning);
        ShowStart();
    }

    public void Shown() { if (ReferenceEquals(View.Content, _start)) _start.Refresh(); else if (ReferenceEquals(View.Content, _plan)) _plan.Refresh(); }

    /// <summary>Leaving the plan also ends the AI's work on it: nobody could see any more what it finds.</summary>
    public void ShowStart() { _agentStop?.Cancel(); Open(_start); _start.Refresh(); }

    private void Open(UserControl view)
    {
        View.Content = view;
        Updates.Visibility = Shell.Show(ReferenceEquals(view, _start) && S.Settings.CheckUpdates is null);
    }

    public void Tell(string title, string text, InfoBarSeverity severity = InfoBarSeverity.Informational, string? action = null, Action? run = null)
    {
        Button? b = null;
        if (action is not null) { b = new Button { Content = action }; b.Click += (_, _) => { Message.IsOpen = false; run!(); }; }
        Message.ActionButton = b;
        (Message.Title, Message.Message, Message.Severity, Message.IsOpen) = (title, text, severity, true);
    }

    // ---- Scan ---------------------------------------------------------------------------------------------------

    public void Scan(ScanKind kind, string? folder) => Shell.Run(async () =>
    {
        if (await ScanNow(kind, folder) && kind != ScanKind.Quick && S.Model.Ready && S.Last!.ForModel > 0) await Look(false);
    });

    private async Task<bool> ScanNow(ScanKind kind, string? folder)
    {
        if (_working) return false;
        _working = true;
        await StopAgent();
        _agent = null;
        Message.IsOpen = false;
        AskReady(false);
        Open(_busy);
        var stop = _busy.Begin("Scanning");
        long bytes = 0;
        try
        {
            var result = await Task.Run(() => S.Scan(kind, folder, p => _busy.Say(p.Step),
                l => { if (!l.Ticked) return; _busy.Find(l.Item.Title, l.Item.Size); _busy.Say("Found " + l.Item.Title, $"{Words.Size(Interlocked.Add(ref bytes, l.Item.Size))} found so far"); }, stop));
            return ShowPlan(result);
        }
        catch (OperationCanceledException) { ShowStart(); }
        catch (Exception x) { Shell.Note(x); ShowStart(); Tell("The scan stopped", x.Message, InfoBarSeverity.Warning); }
        finally { _busy.End(); _working = false; AskReady(true); }
        return false;
    }

    private bool ShowPlan(ScanResult r)
    {
        if (r.DriveFailing) { ShowStart(); Tell("Back up your files now", "Windows expects this drive to fail. Unhaunt will not clean it.", InfoBarSeverity.Error); return false; }
        _plan.Load(new PlanModel(r.Lines, S.World.System), r.Notes, r.ForModel, S.Grew);
        Open(_plan);
        return true;
    }

    // ---- Clean --------------------------------------------------------------------------------------------------

    private void Clean() => Shell.Run(async () =>
    {
        if (_working) return;
        var lines = _plan.Plan.Chosen;
        if (lines.Count > 0) await Carry(stop => S.Clean(lines, s => _busy.Say(s), stop));
    });

    private bool _cleaning;
    private Action? _afterClean;

    private async Task Carry(Func<CancellationToken, RunReport> clean)
    {
        _working = _cleaning = true;
        AskReady(false);
        await StopAgent();
        Open(_busy);
        var stop = _busy.Begin("Cleaning");
        if (_afterClean is not null) _busy.Stop(); // the window was closed while the AI was still being stopped
        try
        {
            var report = await Task.Run(() => clean(stop));
            _result.Load(report);
            Open(_result);
        }
        catch (Exception x)
        {
            // Every step was written down before it was done, so History knows how far it got.
            Shell.Note(x);
            ShowStart();
            Tell("The clean stopped", $"{x.Message} History shows what was done until then.", InfoBarSeverity.Error);
        }
        finally { _busy.End(); _working = _cleaning = false; AskReady(true); }
        _afterClean?.Invoke();
    }

    /// <summary>For the closing window: a clean that is under way ends after the item in hand, and only then the window goes.</summary>
    public bool EndCleanFirst(Action then)
    {
        if (!_cleaning) return false;
        _afterClean = then;
        _busy.Stop();
        return true;
    }

    // ---- The model ----------------------------------------------------------------------------------------------

    private AgentRun? _agent;
    private CancellationTokenSource? _agentStop;
    private Task _agentTask = Task.CompletedTask;

    private void LookFurther() => Shell.Run(async () =>
    {
        if (!S.Model.Usable) Shell.Window.ConnectAi();
        else await Look(_agent is not null);
    });

    /// <summary>The rules' results are on the screen already. What the model finds is added to them, line by line.</summary>
    private async Task Look(bool goOn)
    {
        await StopAgent();
        await Work(() => goOn && _agent is not null ? _agent : _agent = S.Model.Look(Step, Found, n => On(() => _plan.SetCases(n)), (closed, all) => On(() => _plan.Progress(closed, all))), null);
    }

    /// <summary>Waits until the model has really stopped, so that nothing changes the plan while it is being carried out.</summary>
    private async Task StopAgent()
    {
        _agentStop?.Cancel();
        await _agentTask;
    }

    private void On(Action a) => DispatcherQueue.TryEnqueue(() => a());
    private void Step(string step) => On(() => { if (_agentStop is not null) _plan.Agent(step); });
    private void Found(PlanLine line) => On(() => { if (_plan.Plan.Add(line) && ReferenceEquals(View.Content, _plan)) _plan.Refresh(); });

    private Task Work(Func<AgentRun> make, string? asked) => _agentTask = WorkNow(make, asked);

    private async Task WorkNow(Func<AgentRun> make, string? asked)
    {
        using var stop = _agentStop = new CancellationTokenSource();
        using var busy = S.Work();
        Message.IsOpen = false;
        void Retry() { if (asked is null) LookFurther(); else Ask(asked); }
        try
        {
            _plan.Agent("Connecting");
            if (S.Model.Cleared is null) await Task.Run(() => S.Model.Test(n => Step($"A new AI takes a test first, {n} of 60 samples"), stop.Token));
            if (S.Model.Cleared == Clearance.Nothing) { Tell("The AI could not take part", $"{S.Settings.Model} did not pass its entry test, so the plan below comes from fixed rules alone. Another model may do better.{(S.Model.Why is { } why ? $" What went wrong most often: {why}" : "")}", InfoBarSeverity.Warning, "AI settings", () => Shell.Window.ConnectAi()); return; }
            var run = make();
            var end = await Task.Run(() => run.Run(stop.Token));
            if (asked is not null) _plan.Say(end.Answer);
            // Runs behind the last lines it found, which may still be waiting.
            else if (end.Closed > 0) On(() => _plan.Say(Words.AiDid(end.Closed, [.. _plan.Plan.Lines.Where(l => l.FoundBy == "model")])));
            switch (end.Kind)
            {
                case EndKind.Offline: Tell("The AI stopped answering", $"{end.Message} The plan below stays.", InfoBarSeverity.Warning, "Retry", Retry); break;
                case EndKind.Nonsense: Tell("The AI’s answers could not be used", "The plan below stays.", InfoBarSeverity.Warning, "Retry", Retry); break;
            }
        }
        catch (OperationCanceledException) { }
        catch (ModelException x) { Tell("The AI could not take part", $"{x.Message} The plan below comes from fixed rules alone.", InfoBarSeverity.Warning, x.Settings ? "AI settings" : "Retry", x.Settings ? () => Shell.Window.ConnectAi() : Retry); }
        // The next scan and the next clean wait for this task, so nothing that goes wrong here may reach them.
        catch (Exception x) { Shell.Note(x); Tell("The AI stopped working", $"{x.Message} The plan below stays.", InfoBarSeverity.Warning, "Retry", Retry); }
        finally
        {
            _agentStop = null;
            _plan.Agent(null);
            _ = Task.Run(Session.GiveBack);
        }
    }

    private void OnAskKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != global::Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        OnAsk(sender, e);
    }

    private void AskReady(bool on) => AskBar.IsEnabled = AskButton.IsEnabled = on;

    private void OnAsk(object sender, RoutedEventArgs e)
    {
        if (AskBar.Text.Trim().Length == 0 || _working) return;
        if (!S.Model.Ready) { Tell("The ask bar needs an AI", "Connect one in Settings. Scans and cleaning work without it.", InfoBarSeverity.Informational, "Connect an AI", () => Shell.Window.ConnectAi()); return; }
        var words = AskBar.Text.Trim();
        AskBar.Text = "";
        Ask(words);
    }

    private void Ask(string words) => Shell.Run(async () =>
    {
        // An answer needs something to look at. Without a scan, the first question starts one.
        if (S.Last is null || ReferenceEquals(View.Content, _start) || ReferenceEquals(View.Content, _result))
        {
            if (!await ScanNow(ScanKind.Smart, null)) return;
        }
        else await StopAgent();
        Open(_plan);
        _plan.Refresh();
        _plan.Say($"You asked: {words}");
        await Work(() => S.Model.Ask(words, Step, Found), words);
    });

    // ---- Updates ------------------------------------------------------------------------------------------------

    private void OnUpdatesYes(object sender, RoutedEventArgs e) => Answer(true);
    private void OnUpdatesNo(object sender, RoutedEventArgs e) => Answer(false);
    private void Answer(bool yes) { S.Save(S.Settings with { CheckUpdates = yes }); Updates.Visibility = Visibility.Collapsed; }
}
