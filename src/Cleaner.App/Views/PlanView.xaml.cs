using System.Collections.ObjectModel;
using Cleaner.Core;
using Cleaner.Desk;
using Cleaner.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class PlanView : UserControl
{
    public event Action? Clean;
    public event Action? Again;
    public event Action? LookFurther;
    public event Action? StopAgent;

    public PlanModel Plan { get; private set; } = new([]);
    private int _cases;
    private readonly ObservableCollection<GroupRow> _sure = [], _call = [];
    private IReadOnlyList<string> _notes = [];

    public PlanView()
    {
        InitializeComponent();
        (Sure.ItemsSource, Call.ItemsSource) = (_sure, _call);
        Proof.Back += () => Panes.Inside = false;
        Proof.Kept += Refresh;
        Panes.WideChanged += () => { PlaceHints(); ShowOpen(); };
    }

    /// <summary>In a small window the hints scroll with the list, so the list keeps its room.</summary>
    private void PlaceHints()
    {
        var wide = Panes.IsWide;
        (Panel from, Panel to) = wide ? (Lines, Bars) : (Bars, Lines);
        if (!from.Children.Remove(Hints)) return;
        to.Children.Insert(wide ? to.Children.Count : 0, Hints);
        Hints.Margin = wide ? new(0, 8, 0, 0) : new(4, -4, 0, 12);
    }

    private void ShowHints() => Hints.Visibility = Shell.Show(PreviewBar.Visibility == Visibility.Visible || AdminBar.Visibility == Visibility.Visible || NoAi.Visibility == Visibility.Visible);

    public void Load(PlanModel plan, IReadOnlyList<string> notes, int cases, string? answer = null)
    {
        Plan = plan;
        _cases = cases;
        _notes = notes;
        _sure.Clear();
        _call.Clear();
        _open = null;
        Panes.Inside = false;
        Say(answer);
        PreviewBar.Visibility = Shell.Show(Shell.Session.Preview);
        Refresh();
    }

    public void Say(string? answer) { Answer.Text = answer ?? ""; Answer.Visibility = Shell.Show(!string.IsNullOrEmpty(answer)); }

    /// <summary>Null hides the bar. Otherwise it shows what the AI is doing right now.</summary>
    public void Agent(string? step)
    {
        if (step is null || AgentBar.Visibility == Visibility.Collapsed) AgentTitle.Text = "The AI is getting ready";
        AgentBar.Visibility = Shell.Show(step is not null);
        AgentStep.Text = step ?? "";
        SetCases(_cases);
    }

    /// <summary>Both are 0 while the AI is still choosing where to look.</summary>
    public void Progress(int closed, int all) => AgentTitle.Text = all == 0 ? "The AI is going through your folders" : $"The AI is looking into {Math.Min(closed + 1, all):N0} of {all:N0}";

    public void Refresh()
    {
        var groups = Plan.Groups;
        Merge(_sure, [.. groups.Where(g => !g.YourCall)]);
        Merge(_call, [.. groups.Where(g => g.YourCall)]);
        CallPart.Visibility = Shell.Show(_call.Count > 0);
        SureHead.Visibility = CallLine.Visibility = Shell.Show(_sure.Count > 0);
        Notes.Text = string.Join("\n", _notes);
        Notes.Visibility = Shell.Show(_notes.Count > 0);
        SetCases(_cases);
        ShowOpen();
        Totals();
    }

    private string? _open;

    /// <summary>The details of one line: the one that was opened, or the first where both sides fit.</summary>
    private void ShowOpen()
    {
        GroupRow[] rows = [.. _sure, .. _call];
        var row = rows.FirstOrDefault(r => r.Group.Key == _open);
        if (row is null) { Panes.Inside = false; row = rows.FirstOrDefault(); _open = Panes.IsWide ? row?.Group.Key : null; }
        Panes.ListOnly = row is null;
        foreach (var r in rows) r.IsShown = Panes.IsWide && r == row;
        if (row is not null) Proof.Load(row.Group, Plan, Ticked, canGoBack: !Panes.IsWide);
    }

    /// <summary>One item was ticked on the right.</summary>
    private void Ticked()
    {
        foreach (var r in _sure.Concat(_call)) r.Again();
        Totals();
    }

    /// <summary>Only rows that changed are replaced. A new line from the model must not take the keyboard away from the others.</summary>
    private void Merge(ObservableCollection<GroupRow> rows, IReadOnlyList<PlanGroup> groups)
    {
        for (var i = rows.Count - 1; i >= 0; i--) if (groups.All(g => g.Key != rows[i].Group.Key)) rows.RemoveAt(i);
        for (var i = 0; i < groups.Count; i++)
        {
            var at = rows.ToList().FindIndex(r => r.Group.Key == groups[i].Key);
            if (at < 0) { rows.Insert(i, new GroupRow(groups[i], Plan, GroupTicked)); continue; }
            if (at != i) rows.Move(at, i);
            if (rows[i].Group.Lines.SequenceEqual(groups[i].Lines, ReferenceEqualityComparer.Instance)) rows[i].Again();
            else rows[i] = new GroupRow(groups[i], Plan, GroupTicked);
        }
    }

    private void GroupTicked() { Proof.Again(); Totals(); }

    public void SetCases(int n)
    {
        _cases = n;
        var m = Shell.Session.Model;
        var idle = n > 0 && AgentBar.Visibility == Visibility.Collapsed;
        NoAi.Visibility = Shell.Show(idle && !m.Usable);
        NoAiText.Text = m.Ready ? $"{Shell.Session.Settings.Model} did not pass its entry test, so {Words.Count(n, "folder", "folders")} nobody knows stayed unread." : $"The AI took no part. This plan comes from fixed rules. An AI would go through {Words.Count(n, "more folder", "more folders")}.";
        NoAiButton.Content = m.Ready ? "AI settings" : "Connect an AI";
        More.Visibility = Shell.Show(idle && m.Usable);
        More.Content = $"Let the AI look into {Words.Count(n, "more folder", "more folders")}";
        ShowHints();
    }

    private void Totals()
    {
        var chosen = Plan.Chosen;
        Heading.Text = chosen.Count == 0 && Plan.Lines.Any(l => l.Selectable) ? "Nothing is ticked" : Words.Title(chosen);
        CleanButton.Content = Words.CleanButton(chosen);
        CleanButton.IsEnabled = chosen.Count > 0;
        Split.Text = Figures.Breakdown(chosen, Plan.Lines);
        Split.Visibility = Shell.Show(Split.Text.Length > 0);
        SureSum.Text = Sum(_sure);
        CallSum.Text = Sum(_call);
        AdminBar.Visibility = Shell.Show(Words.AdminHint(chosen) is not null);
        AdminBarText.Text = Words.AdminHint(chosen) is { } hint ? $"Windows will ask you once. {hint}" : "";
        ShowHints();
        CleanButton.Visibility = Shell.Show(Plan.Lines.Any(l => l.Selectable));
    }

    private static string Sum(IEnumerable<GroupRow> rows)
    {
        var bytes = Item.SizeOf([.. rows.SelectMany(r => r.Group.Lines).Select(l => l.Item)]);
        return bytes > 0 ? Words.Size(bytes) : "";
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        _open = ((GroupRow)((Button)sender).Tag).Group.Key;
        ShowOpen();
        Panes.Inside = true;
        if (!Panes.IsWide) Proof.TakeFocus();
    }

    private void OnClean(object sender, RoutedEventArgs e) => Clean?.Invoke();
    private void OnAgain(object sender, RoutedEventArgs e) => Again?.Invoke();
    private void OnMore(object sender, RoutedEventArgs e) => LookFurther?.Invoke();
    private void OnStopAgent(object sender, RoutedEventArgs e) => StopAgent?.Invoke();
}
