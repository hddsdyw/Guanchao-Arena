using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static Guanchao.Arena.ArenaStyle;

namespace Guanchao.Arena;

// Owned, non-modal and backed by a short read of the ledger, never by the active player tasks.
internal sealed class StandingsWindow : Window
{
    private readonly StackPanel _rows = new();
    private readonly TextBlock _note = Label("读取本机记录…", 13, Muted);
    private readonly Button _refresh;
    private bool _loading, _again;

    internal StandingsWindow()
    {
        Title = "选手积分 · 本机累计";
        Width = 445; Height = 475; MinWidth = 360; MinHeight = 260;
        Background = ArenaStyle.Canvas;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(18) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _refresh = ArenaStyle.Button("刷新", (_, _) => Refresh());
        DockPanel.SetDock(_refresh, Dock.Right);
        head.Children.Add(_refresh);
        head.Children.Add(Label("本机累计积分", 20, Ink, true));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        _note.Margin = new Thickness(0, 0, 0, 14);
        DockPanel.SetDock(_note, Dock.Top);
        root.Children.Add(_note);
        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _rows
        });
        Content = root;
        Loaded += (_, _) => Refresh();
    }

    internal async void Refresh()
    {
        if (_loading) { _again = true; return; }
        _loading = true;
        _refresh.Visibility = Visibility.Collapsed;
        try
        {
            do
            {
                _again = false;
                var list = await Task.Run(() => MatchHost.Rankings());
                if (!IsVisible) break;
                _rows.Children.Clear();
                _note.Text = "仅统计本机积分目录内已结算的比赛，包含裁判更正。";
                if (list.Length == 0) _rows.Children.Add(Label("暂无已结算的比赛", 15));
                foreach (var item in list)
                {
                    var row = new DockPanel();
                    var score = Label($"{item.Score:0.#} 分", 18, Teal, true);
                    DockPanel.SetDock(score, Dock.Right);
                    row.Children.Add(score);
                    var details = new StackPanel { Margin = new Thickness(0, 0, 7, 0) };
                    details.Children.Add(Label(item.Name, 15, Ink, true));
                    details.Children.Add(Label($"{item.Id}   ·   {item.Played} 场", 13, Muted));
                    row.Children.Add(details);
                    _rows.Children.Add(new Border
                    {
                        Background = Brushes.White, CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 6), Child = row
                    });
                }
            } while (_again && IsVisible);
        }
        catch (Exception)
        {
            _note.Text = "读取本机积分失败，请检查存档后刷新。";
        }
        finally
        {
            _loading = false;
            _refresh.Visibility = Visibility.Visible;
        }
    }
}
