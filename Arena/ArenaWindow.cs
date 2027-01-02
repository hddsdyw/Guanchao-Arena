using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using static Guanchao.Arena.ArenaStyle;

namespace Guanchao.Arena;

internal sealed partial class ArenaWindow : Window
{
    private readonly ConversationView _live = new(), _playback = new();
    private readonly RoundCursor _cursor = new();
    private readonly Border _surface = new()
    {
        Background = Brushes.White, BorderBrush = Stroke, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(3)
    };
    private readonly TextBlock _status = Label("", 15, Teal, true);
    private readonly ComboBox _filter = new() { Width = 88, Height = 32, Margin = new Thickness(0, 3, 8, 3), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _judge = new() { Content = "裁判视角", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) };
    private readonly WrapPanel _reviewBar = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly RoundBar _roundBar;
    private readonly KeyRing _keys;
    private readonly MatchSetup _setup;
    private readonly Button _start, _cancel, _open, _practice, _league, _review, _back, _export, _project, _scores, _personal;
    private StandingsWindow? _standings;
    private Game? _finished, _replay;
    private CancellationTokenSource? _cts;
    private bool _closing, _switching, _scored;
    private bool Busy => _cts != null;
    private bool Watching => _replay != null;

    public ArenaWindow(KeyRing? ring = null, string? savedGeneration = null)
    {
        Title = "观潮竞技场 · 本机展示局";
        Width = 980; Height = 720; MinWidth = 760; MinHeight = 540;
        Background = ArenaStyle.Canvas;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
        var root = new DockPanel { Margin = new Thickness(16, 11, 16, 14) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
        var commands = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _keys = ring ?? new KeyRing();
        _setup = new MatchSetup(this, _keys, plan => Run(null, plan));
        _start = ArenaStyle.Button("整场配置", OnStart);
        _cancel = ArenaStyle.Button("取消比赛", (_, _) => Cancel());
        _cancel.Foreground = Red;
        _cancel.Background = RedWash;
        _scores = ArenaStyle.Button("选手积分", (_, _) => ShowStandings());
        _open = ArenaStyle.Button("打开回放", OnOpenReplay);
        _practice = ArenaStyle.Button("先手练习", (_, _) => new MainWindow { Owner = this }.Show());
        _league = ArenaStyle.Button("六席联赛", (_, _) => new LeagueWindow { Owner = this }.Show());
        _review = ArenaStyle.Button("回看本局", (_, _) => { if (_finished != null) OpenReplay(_finished); }, true);
        _personal = ArenaStyle.Button("记忆记录", (sender, _) =>
        {
            if (sender is Button { ContextMenu: { } menu }) menu.IsOpen = true;
        });
        _back = ArenaStyle.Button("退出回放", (_, _) => LeaveReplay(), true);
        foreach (var action in new[] { _review, _personal, _back, _start, _open, _scores, _cancel, _practice, _league })
            commands.Children.Add(action);
        DockPanel.SetDock(commands, Dock.Right);
        header.Children.Add(commands);
        header.Children.Add(_status);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        _roundBar = new RoundBar(_cursor, RenderReplay);
        _reviewBar.Children.Add(_roundBar);
        foreach (var s in new[] { "全部", "猜测", "加赛", "错误", "得分" }) _filter.Items.Add(s);
        _filter.SelectedIndex = 0;
        _filter.SelectionChanged += (_, _) => Refilter();
        _judge.Checked += (_, _) => Refilter();
        _judge.Unchecked += (_, _) => Refilter();
        _reviewBar.Children.Add(_filter);
        _reviewBar.Children.Add(_judge);
        _project = ArenaStyle.Button("观众投屏", (_, _) =>
        {
            if (_replay != null) MakeProjection(_replay).Show();
        });
        _export = ArenaStyle.Button("导出当前可见", OnExport);
        _reviewBar.Children.Add(_project);
        _reviewBar.Children.Add(_export);
        DockPanel.SetDock(_reviewBar, Dock.Top);
        root.Children.Add(_reviewBar);
        root.Children.Add(_surface);
        Content = root;
        LeaveReplay();
        Loaded += (_, _) =>
        {
            _keys.Restore();
            if (savedGeneration != null) _setup.LoadPair(savedGeneration);
            else _setup.Render();
        };
        Closed += (_, _) => _keys.Dispose();
        Closing += OnClosing;
    }

    private void Setup()
    {
        _surface.Child = _setup;
        _setup.Render();
        _status.Text = "本机展示局";
        _status.ToolTip = null;
        SyncTools();
    }

    private void SyncTools()
    {
        bool idle = !Busy && !Watching;
        _start.Content = ReferenceEquals(_surface.Child, _setup) ? "整场配置" : "安排新对局";
        ArenaStyle.Show(_start, idle);
        ArenaStyle.Show(_practice, idle);
        ArenaStyle.Show(_league, idle);
        ArenaStyle.Show(_open, !Busy);
        ArenaStyle.Show(_cancel, Busy && !_cts!.IsCancellationRequested);
        ArenaStyle.Show(_review, idle && _finished != null);
        ArenaStyle.Show(_personal, idle && _finished?.Points != null && _personal.ContextMenu != null && _surface.Child == _live);
        ArenaStyle.Show(_back, Watching);
        ArenaStyle.Show(_reviewBar, Watching);
        ArenaStyle.Show(_project, Watching && _replay is { } g && (g.Opening != null || g.Events.Count > 0 || g.Error != null));
        ArenaStyle.Show(_export, Watching && _cursor.Visible.Length > 0);
        // Standings are available even while a participant is thinking or cancellation is pending.
    }

    private void ShowStandings()
    {
        if (_standings == null)
        {
            var scores = new StandingsWindow { Owner = this };
            scores.Closed += (_, _) => _standings = null;
            _standings = scores;
            scores.Show();
        }
        else
        {
            if (_standings.WindowState == WindowState.Minimized) _standings.WindowState = WindowState.Normal;
            _standings.Activate();
            _standings.Refresh();
        }
    }

    private void Cancel()
    {
        if (_cts == null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        _status.Text = "正在取消并清理本次对局…";
        SyncTools();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!Busy) return;
        e.Cancel = true;
        _closing = true;
        Cancel();
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (Busy || Watching) return;
        if (!ReferenceEquals(_surface.Child, _setup)) { Setup(); return; }
        var dlg = new OpenFileDialog { Filter = "配置 JSON (*.json)|*.json", Title = "选择配置" };
        if (dlg.ShowDialog(this) != true) return;
        if (MessageBox.Show(this,
                "本程序将在本机执行配置中指定的本地程序，并非沙箱环境，可能产生费用。是否信任并继续？",
                "信任确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Run(dlg.FileName);
    }

    private void BeginMatch(CancellationTokenSource owner)
    {
        _cts = owner;
        _finished = null;
        _replay = null;
        _scored = false;
        _surface.Child = _live;
        _live.Present([], true, "两位选手正在争夺先手…");
        _status.Text = "正在启动比赛…";
        _status.ToolTip = null;
        SyncTools();
    }

    private void UpdateLive(AudienceUpdate change)
    {
        if (change.Items != null)
        {
            _live.Present(change.Items);
            if (!_scored && change.Items.Any(x => x is ResultItem))
            {
                _scored = true;
                _standings?.Refresh();
            }
        }
        if (change.Status != null && _cts?.IsCancellationRequested == false)
            _status.Text = change.Status;
    }

    // Only a local, explicitly selected participant can offer this action.
    // Replay files, even on a trusted machine, cannot supply a viewer or open one.
    private void SetHistoryMenu(CardMatch? plan)
    {
        _personal.ContextMenu = null;
        if (plan == null) return;
        var menu = new ContextMenu { PlacementTarget = _personal, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var card in plan.Cards)
        {
            var selection = new Selection(card);
            try { if (PlayerCards.Resolve(selection, PlayerCards.Home).History == null) continue; }
            catch (Exception) { continue; }
            var item = new MenuItem { Header = $"{card.Name}  ·  {card.Family}" };
            item.Click += (_, _) => _setup.OpenHistory(selection);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) _personal.ContextMenu = menu;
    }

    private async Task Run(string? path, CardMatch? plan = null)
    {
        using var owner = new CancellationTokenSource();
        BeginMatch(owner);
        SetHistoryMenu(plan);
        var progress = new Progress<AudienceUpdate>(change =>
        {
            if (ReferenceEquals(_cts, owner)) UpdateLive(change);
        });
        try
        {
            var game = await Task.Run(() => plan == null ? MatchHost.Start(path!, progress, owner.Token) :
                plan.Play(_keys, progress, owner.Token));
            ShowFinished(game);
        }
        catch (Exception ex)
        {
            _status.Text = "启动比赛失败";
            _live.Present([], true, ex.Message);
        }
        finally
        {
            _cts = null;
            SyncTools();
            if (_closing) Close();
        }
    }

    private void ShowFinished(Game game)
    {
        _live.Present(Archive.Timeline(game, false));
        _finished = game;
        _standings?.Refresh();
        ShowResultStatus(game);
    }

    private void ShowResultStatus(Game game)
    {
        _status.ToolTip = $"对局 {game.MatchId}";
        _status.Text = game.Error == "Cancelled" ? "比赛已取消" :
            game.Error != null || game.Pending != null ? (game.Points == null ? "比赛中断 · 待核实" : "已结算 · 赛后待核实") :
            $"已完赛  ·  第 {game.Events.LastOrDefault()?.Round ?? 0} 轮";
    }

    private void OnOpenReplay(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var dlg = new OpenFileDialog { Filter = "回放 JSON (*.json)|*.json", Title = "打开回放" };
        if (Directory.Exists(MatchHost.Root)) dlg.InitialDirectory = MatchHost.Root;
        if (dlg.ShowDialog(this) != true) return;
        try { OpenReplay(MatchHost.ReadReplay(dlg.FileName)); }
        catch (Exception ex) { _status.Text = "读取回放失败 · " + ex.Message; }
    }

    private void OpenReplay(Game game)
    {
        if (Busy) return;
        var items = Archive.Timeline(game, false);
        _switching = true;
        _judge.IsChecked = false;
        _filter.SelectedIndex = 0;
        _switching = false;
        _replay = game;
        _surface.Child = _playback;
        _cursor.Load(items);
        RenderReplay();
    }

    private void LeaveReplay()
    {
        _replay = null;
        _cursor.Load([]);
        _playback.Present([]);
        if (_finished == null)
        {
            _surface.Child = _setup;
            _status.ToolTip = null;
            _status.Text = "本机展示局";
        }
        else
        {
            _surface.Child = _live;
            ShowResultStatus(_finished);
        }
        SyncTools();
    }

    private void Refilter()
    {
        if (_switching || _replay == null) return;
        string filter = _filter.SelectedIndex switch
        {
            1 => "guess", 2 => "overtime", 3 => "error", 4 => "score", _ => "all"
        };
        var position = _cursor.Round;
        _cursor.Load(Archive.Timeline(_replay, _judge.IsChecked == true, filter));
        _cursor.Seek(position);
        RenderReplay();
    }

    private void RenderReplay()
    {
        if (_replay == null) return;
        _status.ToolTip = $"对局 {_replay.MatchId}";
        _status.Text = _judge.IsChecked == true ? "回放  ·  裁判视角" : "回放  ·  观众视角";
        _roundBar.Sync();
        _playback.Present(_cursor.Visible, true, _cursor.HasNext ? "点击“下一轮”查看首个匹配的轮次。" : "没有匹配的记录");
        SyncTools();
    }

    private Window MakeProjection(Game game)
    {
        var cursor = new RoundCursor();
        cursor.Load(Archive.Timeline(game, false));
        var view = new ConversationView(20);
        var root = new DockPanel { Margin = new Thickness(18), Background = Brushes.White };
        RoundBar? nav = null;
        void Render()
        {
            nav!.Sync();
            view.Present(cursor.Visible, true, cursor.HasNext ? "下一轮开始回放" : "暂无公开记录");
        }
        nav = new RoundBar(cursor, Render) { Margin = new Thickness(10, 8, 10, 4) };
        DockPanel.SetDock(nav, Dock.Top);
        root.Children.Add(nav);
        root.Children.Add(view);
        Render();
        return new Window { Owner = this, Title = "观潮 · 观众回放", FontFamily = FontFamily, Background = ArenaStyle.Canvas,
            Width = 900, Height = 640, MinWidth = 510, MinHeight = 360, Content = root };
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (!Watching || _cursor.Visible.Length == 0) return;
        if (_judge.IsChecked == true && MessageBox.Show(this, "当前是裁判视角，导出内容可能含密封决定。确认导出？", "导出裁判记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var dlg = new SaveFileDialog { Filter = "文本 (*.txt)|*.txt", Title = "导出当前可见", FileName = "replay.txt" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, _cursor.Text);
            _status.Text = "已导出当前可见记录";
        }
        catch (Exception ex) { _status.Text = "导出失败 · " + ex.Message; }
    }
}
