using System.Collections.ObjectModel;
using Cleaner.Desk;
using Cleaner.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

/// <summary>Everything behind one line of the plan: what it is, which app owned it, and what was checked.</summary>
public sealed partial class ProofView : UserControl
{
    public event Action? Back;
    /// <summary>An item left the plan, because the user always keeps it.</summary>
    public event Action? Kept;
    private string? _group;
    private PlanModel _plan = new([]);
    private ObservableCollection<ItemRow> _rows = [];

    public ProofView() => InitializeComponent();

    public void Load(PlanGroup group, PlanModel plan, Action ticked, bool canGoBack)
    {
        Heading.Text = group.Title;
        UnderHeading.Text = group.Subtitle;
        Sum.Text = Words.Amount(group.Lines[0].Group, [.. group.Lines.Select(l => l.Item)]);
        BackButton.Visibility = Shell.Show(canGoBack);
        if (!ReferenceEquals(_plan, plan) || _group != group.Key)
        {
            (_plan, _group) = (plan, group.Key);
            _rows = [.. group.Lines.Select(l => new ItemRow(l, plan, ticked))];
            // One item alone shows its proof at once, where there is room for it.
            if (_rows.Count == 1) _rows[0].Open = !canGoBack;
            List.ItemsSource = _rows;
            return;
        }
        // The AI may add lines while somebody reads. What is open stays open.
        for (var i = _rows.Count - 1; i >= 0; i--) if (!group.Lines.Contains(_rows[i].Line, ReferenceEqualityComparer.Instance)) _rows.RemoveAt(i);
        for (var i = 0; i < group.Lines.Count; i++)
            if (i >= _rows.Count || !ReferenceEquals(_rows[i].Line, group.Lines[i])) _rows.Insert(i, new ItemRow(group.Lines[i], plan, ticked));
        while (_rows.Count > group.Lines.Count) _rows.RemoveAt(_rows.Count - 1);
        Again();
    }

    /// <summary>The whole group was ticked on the left.</summary>
    public void Again() { foreach (var r in _rows) r.Again(); }

    public void TakeFocus() => BackButton.Focus(FocusState.Programmatic);

    private void OnBack(object sender, RoutedEventArgs e) => Back?.Invoke();
    private void OnShow(object sender, RoutedEventArgs e) => Shell.ShowInExplorer(((ItemRow)((Button)sender).Tag).Line.Item.Path);

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        var row = (ItemRow)((Button)sender).Tag;
        Shell.Session.Keep(row.Line.Item);
        _plan.Remove(row.Line);
        Kept?.Invoke();
    }
}
