using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

// Launched in a dedicated player process. It has no connection to the spectator window.
internal sealed class HistoryWindow : Window
{
    private readonly ListBox versions = new() { BorderThickness = new Thickness(0), Background = Brushes.White };
    private readonly TextBlock context = Caption("", 13, "#536D7B");
    private readonly TextBox before = Text(), after = Text(), review = Text();
    private readonly Func<IReadOnlyList<MemoryChange>> read;
    private IReadOnlyList<MemoryChange> items = [];
    private static readonly BrushConverter Colours = new();

    private static TextBlock Caption(string text, double size, string color = "#163247", bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = (Brush)Colours.ConvertFromString(color)!,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap
    };
    private static TextBox Text() => new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontSize = 15, Background = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(0),
        Foreground = (Brush)Colours.ConvertFromString("#1B3545")!
    };
    private static Border Pane(string title, UIElement element, string color)
    {
        var body = new DockPanel();
        var label = Caption(title, 14, color, true);
        DockPanel.SetDock(label, Dock.Top);
        label.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(label);
        body.Children.Add(element);
        return new Border { Background = Brushes.White, CornerRadius = new CornerRadius(11),
            Margin = new Thickness(5), Padding = new Thickness(15), Child = body };
    }

    internal HistoryWindow(string player, Func<IReadOnlyList<MemoryChange>> load)
    {
        read = load;
        Title = "私人记忆记录 · " + player;
        Width = 990; Height = 680; MinWidth = 750; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Background = (Brush)Colours.ConvertFromString("#F0F5F8")!;
        var root = new DockPanel { Margin = new Thickness(15) };
        var header = new StackPanel { Margin = new Thickness(6, 4, 6, 10) };
        header.Children.Add(Caption("私人记忆   /   " + player, 20, bold: true));
        context.Margin = new Thickness(0, 5, 0, 0);
        context.Text = "正在读取此选手的本地记录…";
        header.Children.Add(context);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var side = Pane("版本记录 · 从新到旧", versions, "#48647A");
        side.Width = 219;
        DockPanel.SetDock(side, Dock.Left);
        root.Children.Add(side);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        grid.Children.Add(Pane("变更前", before, "#496079"));
        var next = Pane("变更后", after, "#006A64");
        Grid.SetColumn(next, 1);
        grid.Children.Add(next);
        var note = Pane("选手本人复盘 · 原文", review, "#365A93");
        Grid.SetRow(note, 1); Grid.SetColumnSpan(note, 2);
        grid.Children.Add(note);
        root.Children.Add(grid);
        Content = root;
        versions.SelectionChanged += (_, _) => SelectVersion();
        Loaded += async (_, _) =>
        {
            try { Present(await Task.Run(read)); }
            catch (Exception) { context.Text = "未能完整读取此选手的记录，请核对身份、版本与文件权限。没有改写记忆。"; }
        };
    }

    internal void Present(IReadOnlyList<MemoryChange> changes)
    {
        items = changes;
        versions.Items.Clear();
        foreach (var c in changes)
        {
            var line = new StackPanel { Margin = new Thickness(3, 5, 6, 7) };
            line.Children.Add(Caption($"第 {c.After.Version} 版   {c.Summary}", 14, "#006A64", true));
            line.Children.Add(Caption(c.At.LocalDateTime.ToString("yyyy-MM-dd  HH:mm:ss"), 12, "#546F7A"));
            versions.Items.Add(line);
        }
        if (items.Count != 0) versions.SelectedIndex = 0;
        else context.Text = "还没有记录。这名选手完成首次赛后复盘后，会在这里显示变更前后的记忆。";
    }

    private void SelectVersion()
    {
        int i = versions.SelectedIndex;
        if (i < 0 || i >= items.Count) return;
        var change = items[i];
        context.Text = $"第 {change.After.Version} 版   ·   {change.At.LocalDateTime:yyyy-MM-dd HH:mm:ss}   ·   {change.Summary}   ·   对局 {change.MatchId}";
        before.Text = change.Before.Text.Length == 0 ? "（空记忆）" : change.Before.Text;
        after.Text = change.After.Text.Length == 0 ? "（空记忆）" : change.After.Text;
        review.Text = change.Review;
        foreach (var box in new[] { before, after, review }) box.ScrollToHome();
    }

    public static int Open(string root, string family, string id, string model, string project = SeatMemory.Personal)
    {
        var window = new HistoryWindow($"{family} · {model} · {id}", () => SeatMemory.History(root, family, id, model, project));
        return new Application().Run(window);
    }
}
