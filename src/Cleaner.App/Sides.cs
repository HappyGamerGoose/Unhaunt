using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App;

/// <summary>A list, and what is behind its open line: side by side where there is room, one at a time where there is not.</summary>
public sealed partial class Sides : Grid
{
    /// <summary>From this width on, both fit.</summary>
    public double WideFrom { get; set; } = 780;
    /// <summary>How much of the width the list gets.</summary>
    public double ListShare { get; set; } = 0.42;
    public bool IsWide { get; private set; } = true;
    /// <summary>In a small window: the details are shown, not the list.</summary>
    public bool Inside { get; set { field = value; Arrange(); } }
    /// <summary>There is nothing to open, so the list has all the room.</summary>
    public bool ListOnly { get; set { field = value; Arrange(); } }
    public event Action? WideChanged;

    public Sides()
    {
        ColumnSpacing = 16;
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new());
        Loaded += (_, _) => Arrange();
        SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= WideFrom;
            if (wide == IsWide) return;
            IsWide = wide;
            Arrange();
            WideChanged?.Invoke();
        };
    }

    private void Arrange()
    {
        if (Children.Count < 2 || Children[0] is not FrameworkElement list || Children[1] is not FrameworkElement details) return;
        var both = IsWide && !ListOnly;
        list.Visibility = Shell.Show(both || ListOnly || !Inside);
        details.Visibility = Shell.Show(both || !ListOnly && Inside);
        ColumnDefinitions[0].Width = new GridLength(both ? ListShare : 1, GridUnitType.Star);
        ColumnDefinitions[1].Width = both ? new GridLength(1 - ListShare, GridUnitType.Star) : new GridLength(0);
        ColumnSpacing = both ? 16 : 0;
        SetColumn(list, 0);
        SetColumn(details, both ? 1 : 0);
    }
}
