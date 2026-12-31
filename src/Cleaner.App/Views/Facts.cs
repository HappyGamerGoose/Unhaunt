using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

/// <summary>A figure with its name, and perhaps something to do about it.</summary>
public sealed record Fact(string Label, string Value, string? Action = null, Action? Run = null);

/// <summary>A few figures side by side, with a line between each.</summary>
public sealed partial class Facts : Grid
{
    public void Set(params Fact?[] facts)
    {
        Children.Clear();
        ColumnDefinitions.Clear();
        foreach (var fact in facts.OfType<Fact>())
        {
            var at = ColumnDefinitions.Count;
            ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var column = new StackPanel { Padding = new(20, 14, 16, 14), Spacing = 2 };
            column.Children.Add(Text(fact.Label, "Quiet"));
            column.Children.Add(Text(fact.Value, "SubtitleTextBlockStyle"));
            if (fact.Action is { } words)
            {
                var link = new HyperlinkButton { Content = words, Padding = new(0, 2, 0, 0) };
                link.Click += (_, _) => fact.Run!();
                column.Children.Add(link);
            }
            SetColumn(column, at);
            Children.Add(column);
            if (at == 0) continue;
            var line = new Border { Style = Look("Divider"), Width = 1, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 12, 0, 12) };
            SetColumn(line, at);
            Children.Add(line);
        }
    }

    private static Style Look(string name) => (Style)Application.Current.Resources[name];
    private static TextBlock Text(string text, string style) => new() { Text = text, Style = Look(style), TextWrapping = TextWrapping.Wrap };
}
