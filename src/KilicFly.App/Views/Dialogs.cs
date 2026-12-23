using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KilicFly.Core;

namespace KilicFly.App.Views;

/// <summary>Small dialogs built in code so they pick up the app's dark styles without extra XAML files.</summary>
public static class Dialogs
{
    private static Window MakeWindow(string title, double width)
    {
        var w = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.FindResource("Bg"),
            Foreground = (Brush)Application.Current.FindResource("Text"),
            FontFamily = (FontFamily)Application.Current.FindResource("AppFont"),
            FontSize = 14,
            ShowInTaskbar = false,
        };
        if (Application.Current.MainWindow is { IsLoaded: true } owner && owner != w) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w;
    }

    private static Style Primary => (Style)Application.Current.FindResource("Primary");

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.FindResource("Label"),
        Margin = new Thickness(0, 12, 0, 3),
    };

    /// <summary>Shows read-only text (a weather briefing) in a monospaced, copyable box.</summary>
    public static void ShowText(string title, string text)
    {
        var w = MakeWindow(title, 760);
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 560,
        };
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, Padding = new Thickness(16, 4, 16, 4), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(box);
        panel.Children.Add(close);
        w.Content = panel;
        w.ShowDialog();
    }

    /// <summary>Asks for one line of text. Null when cancelled.</summary>
    public static string? AskText(string title, string prompt, string initial)
    {
        var w = MakeWindow(title, 380);
        var box = new TextBox { Text = initial, MaxLength = 40 };
        var ok = new Button { Content = "OK", Style = Primary, IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };
        ok.Click += (_, _) => w.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(Label(prompt));
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    /// <summary>The new-career form: name, home airport, starting license and difficulty. <paramref name="airportExists"/> checks the ICAO code.</summary>
    public static (string Name, string Home, GameMode Mode, CareerStart Start)? NewCareer(string defaultName, string defaultHome, Func<string, bool> airportExists, bool canCancel)
    {
        var w = MakeWindow("KilicFly: new career", 520);
        var name = new TextBox { Text = defaultName, MaxLength = 40 };
        var home = new TextBox { Text = defaultHome, MaxLength = 8, CharacterCasing = CharacterCasing.Upper };
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Bad"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Margin = new Thickness(20, 20, 20, 0) };
        panel.Children.Add(new TextBlock { Text = "Start your career", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Label("Pilot name"));
        panel.Children.Add(name);
        panel.Children.Add(Label("Home airport (ICAO)"));
        panel.Children.Add(home);
        panel.Children.Add(Label("Starting license"));
        var starts = AddChoices(panel, "start", CareerStarts.All, CareerStarts.Beginner, s => (s.Name, s.Description));
        panel.Children.Add(Label("Difficulty (can't be changed later)"));
        var modes = AddChoices(panel, "mode", GameModes.All, GameModes.Normal, m => (m.Name, m.Description));

        var start = new Button { Content = "Start career", Style = Primary, IsDefault = true, Padding = new Thickness(18, 5, 18, 5), Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(start);
        if (canCancel) buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 5, 12, 5) });

        // On a small or strongly scaled screen the choices scroll, and the error and the buttons stay in view.
        var footer = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
        footer.Children.Add(error);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        var layout = new DockPanel();
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        w.Content = layout;
        w.MaxHeight = SystemParameters.WorkArea.Height;

        start.Click += (_, _) =>
        {
            if (name.Text.Trim().Length == 0) { error.Text = "Type a pilot name."; return; }
            if (!airportExists(home.Text.Trim())) { error.Text = $"Unknown airport {home.Text.Trim()}. Use an ICAO code such as LTBA."; return; }
            w.DialogResult = true;
        };
        w.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        if (w.ShowDialog() != true) return null;
        return (name.Text.Trim(), IcaoCode.Clean(home.Text), Chosen(modes), Chosen(starts));
    }

    /// <summary>Adds one radio button per item, each with a title and an explanation.</summary>
    private static List<(RadioButton Button, T Item)> AddChoices<T>(Panel panel, string group, IEnumerable<T> items, T selected, Func<T, (string Title, string Text)> describe)
    {
        var choices = new List<(RadioButton Button, T Item)>();
        foreach (var item in items)
        {
            var (title, text) = describe(item);
            var rb = new RadioButton
            {
                GroupName = group,
                IsChecked = ReferenceEquals(item, selected),
                Margin = new Thickness(0, 6, 0, 0),
                Style = (Style)Application.Current.FindResource("Choice"),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = title, FontWeight = FontWeights.SemiBold },
                        new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Left,
                                        Foreground = (Brush)Application.Current.FindResource("Muted") },
                    },
                },
            };
            choices.Add((rb, item));
            panel.Children.Add(rb);
        }
        return choices;
    }

    private static T Chosen<T>(List<(RadioButton Button, T Item)> choices) => choices.First(c => c.Button.IsChecked == true).Item;
}
