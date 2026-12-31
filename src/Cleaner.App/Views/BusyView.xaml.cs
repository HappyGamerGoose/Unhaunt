using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Cleaner.Core;
using Cleaner.Desk;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

/// <summary>Shows the newest step five times a second, however fast the steps come.</summary>
public sealed partial class BusyView : UserControl
{
    private readonly DispatcherQueueTimer _timer;
    private volatile string _step = "";
    private volatile string _found = "";
    private CancellationTokenSource? _stop;
    private readonly ConcurrentQueue<ResultRow> _new = new();
    private readonly ObservableCollection<ResultRow> _latest = [];

    public BusyView()
    {
        InitializeComponent();
        Latest.ItemsSource = _latest;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += (_, _) =>
        {
            if (Step.Text != _step) Step.Text = _step;
            if (Found.Text != _found) Found.Text = _found;
            while (_new.TryDequeue(out var row))
            {
                _latest.Insert(0, row);
                if (_latest.Count > 5) _latest.RemoveAt(5);
                Finds.Opacity = 1;
            }
        };
    }

    public CancellationToken Begin(string title)
    {
        _stop = new CancellationTokenSource();
        (_found, _step) = (title, "");
        (Found.Text, Step.Text) = (title, "");
        StopButton.IsEnabled = true;
        _new.Clear();
        _latest.Clear();
        Finds.Opacity = 0;
        // Only a scan finds things.
        Finds.Visibility = Shell.Show(title == "Scanning");
        _timer.Start();
        return _stop.Token;
    }

    /// <summary>May be called from any thread.</summary>
    public void Say(string step, string? found = null) { _step = step; if (found is not null) _found = found; }

    /// <summary>May be called from any thread.</summary>
    public void Find(string title, long bytes) => _new.Enqueue(new ResultRow(Unseen.Remove(title), "", bytes > 0 ? Words.Size(bytes) : ""));

    public void End() { _timer.Stop(); _stop?.Dispose(); _stop = null; }

    private void OnStop(object sender, RoutedEventArgs e) => Stop();

    public void Stop()
    {
        StopButton.IsEnabled = false;
        Say("Stopping");
        _stop?.Cancel();
    }
}
