using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Guanchao.Arena;

internal sealed class LeagueWindow : Window
{
    private sealed class ChatMessage
    {
        public required int DialogueRound { get; init; }
        public required int SeatIndex { get; init; }
        public required string Text { get; init; }
    }

    private sealed class FixtureViewState
    {
        public readonly object Gate = new();
        public required string FixtureId { get; init; }
        public required int ScheduleRound { get; init; }
        public required int Slot { get; init; }
        public required Seat[] Seats { get; init; }
        public int DialogueRound;
        public int Stage;
        public string Status = "未开始";
        public int ActiveSeat = -1;
        public readonly List<ChatMessage> Messages = [];
        public Game? CompletedGame;
    }

    private sealed class ChatTimelineView
    {
        public required ScrollViewer Root { get; init; }
        public required StackPanel Stack { get; init; }
        public required TextBlock EmptyHint { get; init; }
        public required bool Enlarged { get; init; }
        public string? BoundFixtureId;
        public int RenderedMessageCount;
        public readonly HashSet<int> RenderedRounds = [];
        // Each overview/zoom timeline owns its own reading positions on the UI thread.
        public readonly Dictionary<string, double?> Positions = new(StringComparer.Ordinal);
    }

    private sealed class MatchSlotView
    {
        public required Border Root { get; init; }
        public required TextBlock Header { get; init; }
        public required Button PauseBtn { get; init; }
        public required Button ZoomOrReturnBtn { get; init; }
        public required Button ReplayBtn { get; init; }
        public required TextBlock[] SeatIdentities { get; init; }
        public required ChatTimelineView Timeline { get; init; }
        public string? CurrentFixtureId;
    }

    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(21, 112, 148));
    private static readonly Brush Soft = new SolidColorBrush(Color.FromRgb(240, 247, 250));
    private static readonly Brush CardBg = Brushes.White;
    private static readonly Brush CardBorder = new SolidColorBrush(Color.FromRgb(70, 160, 180));
    private static readonly Brush BodyText = new SolidColorBrush(Color.FromRgb(31, 41, 55));
    private static readonly Brush MutedText = new SolidColorBrush(Color.FromRgb(107, 114, 128));
    private static readonly Brush SeatABg = new SolidColorBrush(Color.FromRgb(217, 242, 236));
    private static readonly Brush SeatBBg = new SolidColorBrush(Color.FromRgb(224, 231, 255));
    private static readonly Brush SeatAFg = new SolidColorBrush(Color.FromRgb(15, 118, 110));
    private static readonly Brush SeatBFg = new SolidColorBrush(Color.FromRgb(55, 48, 163));

    private readonly ComboBox _roundSelector = new() { Width = 120 };
    private readonly CheckBox _judge = new() { Content = "裁判视角", IsChecked = false };
    private readonly CheckBox _revealCompleted = new() { Content = "完赛公开真名", IsChecked = true };
    private readonly TextBlock _banner = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = Accent };
    private readonly ContentControl _body = new();
    private readonly List<ChatTimelineView> _visibleTimelines = [];
    private readonly List<string> _visibleHeaders = [];

    private readonly ConcurrentDictionary<string, FixtureViewState> _fixtureStates = new(StringComparer.Ordinal);
    private LeagueSchedule? _schedule;
    private LeagueCoordinator? _coordinator;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _closing;
    private int _refreshQueued;

    private int _displayScheduleRound = 1;
    private string? _zoomedFixtureId;
    private string? _replayFixtureId;
    private Game? _replayGame;
    private string _replayFilter = "all";
    private readonly RoundCursor _replayRounds = new();
    private string _statusNotice = "";
    private bool _suppressRoundEvent;
    private UIElement? _replayView;
    private ConversationView? _replayConversation;
    private RoundBar? _replayNav;
    private ComboBox? _replayFilterBox;
    private bool _suppressFilterEvent;
    private Grid? _emptyGrid;
    private Grid? _overviewGrid;
    private MatchSlotView[]? _overviewSlots;
    private MatchSlotView? _zoomedSlot;

    internal string? ZoomedFixtureId => _zoomedFixtureId;
    internal string? ReplayFixtureId => _replayFixtureId;
    internal int DisplayScheduleRound => _displayScheduleRound;
    internal int VisibleTimelineCount => _visibleTimelines.Count;
    internal IReadOnlyList<string> VisibleHeaders => _visibleHeaders;
    internal string CurrentReplayText => _replayRounds.Text;

    public LeagueWindow()
    {
        Title = "观潮竞技场 · 六席联赛面板";
        Width = 1240; Height = 820; MinWidth = 920; MinHeight = 620;
        Background = Soft;

        var root = new DockPanel { Margin = new Thickness(14) };
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        top.Children.Add(MakeBtn("选择联赛配置并开赛", OnStart));
        top.Children.Add(MakeBtn("取消联赛", OnCancel));
        top.Children.Add(MakeBtn("返回六席总览", (_, _) => ExitZoomAndReplay()));
        top.Children.Add(MakeBtn("打开历史回放", OnOpenArchiveReplay));

        for (int r = 1; r <= League.RoundCount; r++) _roundSelector.Items.Add($"赛程第 {r} 轮");
        _roundSelector.SelectedIndex = 0;
        _roundSelector.Margin = new Thickness(0, 0, 8, 8);
        _roundSelector.SelectionChanged += (_, _) =>
        {
            if (_suppressRoundEvent || _roundSelector.SelectedIndex < 0) return;
            SelectScheduleRound(_roundSelector.SelectedIndex + 1);
        };
        top.Children.Add(_roundSelector);

        _judge.Margin = new Thickness(6, 5, 8, 8);
        _judge.Checked += (_, _) => { RebuildReplayRounds(); RefreshView(); };
        _judge.Unchecked += (_, _) => { RebuildReplayRounds(); RefreshView(); };
        top.Children.Add(_judge);

        _revealCompleted.Margin = new Thickness(6, 5, 8, 8);
        _revealCompleted.Checked += (_, _) => RefreshView();
        _revealCompleted.Unchecked += (_, _) => RefreshView();
        top.Children.Add(_revealCompleted);

        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        _banner.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(_banner, Dock.Top);
        root.Children.Add(_banner);

        root.Children.Add(_body);
        Content = root;

        Closing += OnClosing;
        RefreshView();
    }

    private static Button MakeBtn(string text, RoutedEventHandler onClick, bool compact = false)
    {
        var b = new Button
        {
            Content = text,
            Margin = compact ? new Thickness(0, 0, 6, 4) : new Thickness(0, 0, 8, 8),
            Padding = compact ? new Thickness(8, 3, 8, 3) : new Thickness(12, 6, 12, 6),
            Background = Accent,
            Foreground = Brushes.White,
            BorderBrush = Accent,
            FontWeight = FontWeights.SemiBold
        };
        b.Click += onClick;
        return b;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _cts?.Cancel();
        if (_busy)
        {
            e.Cancel = true;
            _closing = true;
            _banner.Text = "正在取消联赛并等待子进程清理…";
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            _statusNotice = "已请求取消联赛…";
            UpdateBanner();
        }
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new OpenFileDialog { Filter = "联赛配置 JSON (*.json)|*.json", Title = "选择六人联赛配置" };
        if (dlg.ShowDialog(this) != true) return;
        if (MessageBox.Show(this,
                "本程序将在本机并发执行配置中指定的本地程序，并非沙箱环境，可能产生费用。是否信任并继续？",
                "信任确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        LeagueRunConfig cfg;
        try
        {
            using var stream = new FileStream(dlg.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[65537];
            int total = 0;
            while (total < buf.Length)
            {
                int read = stream.Read(buf, total, buf.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > 65536) throw new InvalidDataException("配置文件过大");
            var text = new System.Text.UTF8Encoding(false, true).GetString(buf, 0, total).TrimStart('\uFEFF');
            cfg = JsonSerializer.Deserialize<LeagueRunConfig>(text, MatchHost.Json) ?? throw new InvalidDataException("配置无效");
            LeagueRunner.ValidateConfigCore(cfg, requirePlayersExist: true);
        }
        catch (Exception ex)
        {
            _statusNotice = "配置无效：" + ex.Message;
            UpdateBanner();
            return;
        }

        var schedule = League.Generate(cfg.Seats, cfg.RequireThreeMirrors);
        var coordinator = new LeagueCoordinator(cfg);
        _statusNotice = "";
        LoadSchedule(schedule, coordinator);

        _busy = true;
        _closing = false;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        try
        {
            var result = await Task.Run(() => LeagueRunner.RunAsync(cfg, coordinator, token: token, onProgress: OnFixtureProgress));
            _statusNotice = result.HasErrors
                ? $"联赛结束（部分场次有异常，共 {result.Fixtures.Length} 场，峰值并发 {result.PeakActiveCalls}）"
                : $"联赛完成（共 {result.Fixtures.Length} 场，峰值并发 {result.PeakActiveCalls}）";
            RefreshView();
        }
        catch (Exception ex)
        {
            _statusNotice = "联赛失败：" + ex.Message;
            UpdateBanner();
        }
        finally
        {
            _busy = false;
            _cts?.Dispose();
            _cts = null;
            if (_closing) Close();
        }
    }

    private async void OnOpenArchiveReplay(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { InitialDirectory = MatchHost.Root, Filter = "回放 JSON (*.json)|*.json", Title = "打开历史回放（不暂停运行中场次）" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var path = dlg.FileName;
            var game = await Task.Run(() => MatchHost.ReadReplay(path));
            _statusNotice = "";
            OpenExternalReplay(game);
        }
        catch (Exception ex)
        {
            _statusNotice = "读取回放失败：" + ex.Message;
            UpdateBanner();
        }
    }

    internal void LoadSchedule(LeagueSchedule schedule, LeagueCoordinator? coordinator)
    {
        _schedule = schedule;
        _coordinator = coordinator;
        _fixtureStates.Clear();
        foreach (var rnd in schedule.Rounds)
        {
            foreach (var fx in rnd.Fixtures)
            {
                _fixtureStates[fx.FixtureId] = new FixtureViewState
                {
                    FixtureId = fx.FixtureId,
                    ScheduleRound = fx.ScheduleRound,
                    Slot = fx.Slot,
                    Seats = fx.Seats
                };
            }
        }
        _displayScheduleRound = 1;
        _zoomedFixtureId = null;
        _replayFixtureId = null;
        _replayGame = null;
        ResetSlotBindings();
        _suppressRoundEvent = true;
        _roundSelector.SelectedIndex = 0;
        _suppressRoundEvent = false;
        RefreshView();
    }

    internal void OnFixtureProgress(FixtureProgressEvent ev)
    {
        if (!_fixtureStates.TryGetValue(ev.FixtureId, out var st)) return;
        lock (st.Gate)
        {
            if (ev.DialogueRound > st.DialogueRound) st.DialogueRound = ev.DialogueRound;
            if (ev.Stage > st.Stage) st.Stage = ev.Stage;
            switch (ev.Kind)
            {
                case "acting":
                    st.Status = _coordinator?.IsFixturePaused(ev.FixtureId) == true ? "已暂停" : "进行中";
                    st.ActiveSeat = ev.SeatIndex;
                    break;
                case "say":
                    st.Status = _coordinator?.IsFixturePaused(ev.FixtureId) == true ? "已暂停" : "进行中";
                    st.ActiveSeat = -1;
                    var text = ev.Text;
                    if (ev.SeatIndex is 0 or 1 && !string.IsNullOrEmpty(text))
                        st.Messages.Add(new ChatMessage
                        {
                            DialogueRound = ev.DialogueRound,
                            SeatIndex = ev.SeatIndex,
                            Text = text
                        });
                    break;
                case "state":
                    st.Status = _coordinator?.IsFixturePaused(ev.FixtureId) == true ? "已暂停" : "进行中";
                    st.ActiveSeat = -1;
                    break;
                case "completed":
                    st.Status = "已完成";
                    st.ActiveSeat = -1;
                    _coordinator?.ResumeFixture(ev.FixtureId);
                    if (ev.CompletedGame != null) st.CompletedGame = ev.CompletedGame;
                    break;
                case "error":
                    st.Status = string.IsNullOrEmpty(ev.Text) ? "异常" : $"异常({ev.Text})";
                    st.ActiveSeat = -1;
                    _coordinator?.ResumeFixture(ev.FixtureId);
                    if (ev.CompletedGame != null) st.CompletedGame = ev.CompletedGame;
                    break;
            }
        }
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (_replayGame != null)
            {
                UpdateBanner();
                return;
            }
            RefreshView();
        }, DispatcherPriority.Background);
    }

    internal void SelectScheduleRound(int scheduleRound)
    {
        if (scheduleRound is < 1 or > League.RoundCount) return;
        _displayScheduleRound = scheduleRound;
        _zoomedFixtureId = null;
        _suppressRoundEvent = true;
        _roundSelector.SelectedIndex = scheduleRound - 1;
        _suppressRoundEvent = false;
        // Switching displayed schedule round NEVER pauses or blocks running matches.
        RefreshView();
    }

    internal void ZoomFixture(string fixtureId)
    {
        if (!_fixtureStates.ContainsKey(fixtureId)) return;
        _zoomedFixtureId = fixtureId;
        _replayFixtureId = null;
        _replayGame = null;
        RefreshView();
    }

    internal void OpenFixtureReplay(string fixtureId)
    {
        if (!_fixtureStates.TryGetValue(fixtureId, out var st)) return;
        Game? game;
        lock (st.Gate) game = st.CompletedGame;
        if (game == null) return;
        _replayFixtureId = fixtureId;
        _replayGame = game;
        _replayFilter = "all";
        RebuildReplayRounds();
        RefreshView();
    }

    internal void OpenExternalReplay(Game game)
    {
        _replayFixtureId = $"归档-{game.MatchId[..Math.Min(8, game.MatchId.Length)]}";
        _replayGame = game;
        _replayFilter = "all";
        RebuildReplayRounds();
        RefreshView();
    }

    internal void ExitZoomAndReplay()
    {
        _zoomedFixtureId = null;
        _replayFixtureId = null;
        _replayGame = null;
        RefreshView();
    }

    internal void SetJudgeView(bool enabled)
    {
        _judge.IsChecked = enabled;
        RebuildReplayRounds();
        RefreshView();
    }

    internal void SetRevealCompleted(bool enabled)
    {
        _revealCompleted.IsChecked = enabled;
        RefreshView();
    }

    internal void ReplayStep(int delta)
    {
        _replayRounds.Step(delta);
        RefreshView();
    }

    internal void ReplayToggleAll()
    {
        _replayRounds.Toggle();
        RefreshView();
    }

    internal void SetReplayFilter(string filter)
    {
        if (filter is not ("all" or "guess" or "overtime" or "error" or "score")) return;
        _replayFilter = filter;
        RebuildReplayRounds();
        RefreshView();
    }

    private static bool IsTerminal(FixtureViewState st)
    {
        lock (st.Gate)
            return st.Status == "已完成" || st.Status.StartsWith("异常", StringComparison.Ordinal);
    }

    internal void TogglePause(string fixtureId)
    {
        if (_coordinator == null || !_fixtureStates.TryGetValue(fixtureId, out var st) || IsTerminal(st)) return;
        if (_coordinator.IsFixturePaused(fixtureId))
        {
            _coordinator.ResumeFixture(fixtureId);
            lock (st.Gate) if (st.Status == "已暂停") st.Status = "进行中";
        }
        else
        {
            _coordinator.PauseFixture(fixtureId);
            lock (st.Gate) if (st.Status != "已完成" && !st.Status.StartsWith("异常", StringComparison.Ordinal)) st.Status = "已暂停";
        }
        RefreshView();
    }

    private void RebuildReplayRounds()
    {
        _replayRounds.Load(_replayGame == null ? [] : Archive.Timeline(_replayGame, _judge.IsChecked == true, _replayFilter));
    }

    private static string StageLabel(int stage) => stage switch
    {
        0 => "常规",
        1 => "加赛1",
        2 => "加赛2",
        _ => $"阶段{stage}"
    };

    private string FormatHeader(FixtureViewState st)
    {
        lock (st.Gate)
            return $"赛程第 {st.ScheduleRound} 轮 · 第 {st.Slot} 场（{st.FixtureId}）｜对话第 {st.DialogueRound} 轮（{StageLabel(st.Stage)}）｜{st.Status}";
    }

    private string FormatSeatLabel(FixtureViewState st, int seatIdx)
    {
        bool judge = _judge.IsChecked == true;
        bool revealCompleted = _revealCompleted.IsChecked == true;
        bool reveal;
        lock (st.Gate) reveal = judge || (revealCompleted && st.CompletedGame?.Points != null);
        var seat = st.Seats[seatIdx];
        string alias = "甲乙"[seatIdx].ToString();
        return reveal ? $"{alias} · {seat.Name}（{seat.Family}/{seat.Model}）" : $"{alias}（匿名选手）";
    }

    private void UpdateBanner()
    {
        var baseText = _schedule != null
            ? $"赛程第 {_displayScheduleRound} / {League.RoundCount} 轮 · 共 {_schedule.TotalMatches} 场（含 {_schedule.FamilyMirrorMatches} 场镜像）"
                + (_zoomedFixtureId != null ? $" ｜ 已放大：{_zoomedFixtureId}（其他场次后台照常运行）" : "")
                + (_replayFixtureId != null ? $" ｜ 回放中：{_replayFixtureId}（不阻塞其他场次，零模型调用）" : "")
            : "就绪｜请选择六人联赛配置开始，或打开历史回放";
        _banner.Text = string.IsNullOrEmpty(_statusNotice) ? baseText : $"{baseText} ｜ {_statusNotice}";
    }

    private void ResetSlotBindings()
    {
        if (_overviewSlots != null)
            foreach (var mv in _overviewSlots) ResetMatchSlot(mv);
        if (_zoomedSlot != null) ResetMatchSlot(_zoomedSlot);
    }

    private static void ResetMatchSlot(MatchSlotView view)
    {
        view.CurrentFixtureId = null;
        view.SeatIdentities[0].Text = "甲";
        view.SeatIdentities[1].Text = "乙";
        ResetTimeline(view.Timeline);
    }

    private static void ResetTimeline(ChatTimelineView timeline)
    {
        timeline.Positions.Clear();
        timeline.BoundFixtureId = null;
        timeline.RenderedMessageCount = 0;
        timeline.RenderedRounds.Clear();
        timeline.Stack.Children.Clear();
        timeline.EmptyHint.Visibility = Visibility.Visible;
        timeline.Stack.Children.Add(timeline.EmptyHint);
    }

    private static bool IsAtBottom(ScrollViewer view) =>
        view.VerticalOffset + view.ViewportHeight >= view.ExtentHeight - 1.0;

    internal void RefreshView()
    {
        _visibleTimelines.Clear();
        _visibleHeaders.Clear();
        UpdateBanner();

        if (_replayGame != null)
        {
            SyncReplayView();
            if (!ReferenceEquals(_body.Content, _replayView)) _body.Content = _replayView;
            return;
        }

        if (_schedule == null)
        {
            EnsureEmptyGrid();
            if (!ReferenceEquals(_body.Content, _emptyGrid)) _body.Content = _emptyGrid;
            return;
        }

        if (_zoomedFixtureId != null && _fixtureStates.TryGetValue(_zoomedFixtureId, out var zoomed))
        {
            var view = EnsureZoomedView();
            SyncMatchSlot(view, zoomed);
            if (!ReferenceEquals(_body.Content, view.Root)) _body.Content = view.Root;
            return;
        }

        var round = _schedule.Rounds[_displayScheduleRound - 1];
        EnsureOverviewView();
        for (int i = 0; i < round.Fixtures.Length; i++)
        {
            var st = _fixtureStates[round.Fixtures[i].FixtureId];
            SyncMatchSlot(_overviewSlots![i], st);
        }
        if (!ReferenceEquals(_body.Content, _overviewGrid)) _body.Content = _overviewGrid;
    }

    private void EnsureEmptyGrid()
    {
        if (_emptyGrid != null) return;
        var grid = new Grid();
        for (int c = 0; c < 3; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int c = 0; c < 3; c++)
        {
            var hint = new TextBlock
            {
                Text = "等待开赛…",
                TextWrapping = TextWrapping.Wrap,
                Foreground = MutedText,
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var border = new Border
            {
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(4),
                Padding = new Thickness(8),
                Child = hint
            };
            Grid.SetColumn(border, c);
            grid.Children.Add(border);
        }
        _emptyGrid = grid;
    }

    private void EnsureOverviewView()
    {
        if (_overviewGrid != null && _overviewSlots != null) return;
        var grid = new Grid();
        var slots = new MatchSlotView[3];
        for (int i = 0; i < 3; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mv = CreateMatchSlot(enlarged: false);
            Grid.SetColumn(mv.Root, i);
            grid.Children.Add(mv.Root);
            slots[i] = mv;
        }
        _overviewSlots = slots;
        _overviewGrid = grid;
    }

    private MatchSlotView EnsureZoomedView()
    {
        return _zoomedSlot ??= CreateMatchSlot(enlarged: true);
    }

    private MatchSlotView CreateMatchSlot(bool enlarged)
    {
        var outer = new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(4),
            Padding = new Thickness(8)
        };
        var dock = new DockPanel();
        var header = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = Accent, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);

        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        MatchSlotView? holder = null;
        var pauseBtn = MakeBtn("暂停", (_, _) => { if (holder?.CurrentFixtureId is { } id) TogglePause(id); }, compact: true);
        var zoomBtn = enlarged
            ? MakeBtn("返回", (_, _) => ExitZoomAndReplay(), compact: true)
            : MakeBtn("放大", (_, _) => { if (holder?.CurrentFixtureId is { } id) ZoomFixture(id); }, compact: true);
        var replayBtn = MakeBtn("回放", (_, _) => { if (holder?.CurrentFixtureId is { } id) OpenFixtureReplay(id); }, compact: true);
        tools.Children.Add(pauseBtn);
        tools.Children.Add(zoomBtn);
        tools.Children.Add(replayBtn);
        DockPanel.SetDock(tools, Dock.Top);
        dock.Children.Add(tools);

        var identities = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        identities.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identities.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var idA = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = SeatAFg,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 4, 0)
        };
        var idB = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = SeatBFg,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextAlignment = TextAlignment.Right,
            Margin = new Thickness(4, 0, 0, 0)
        };
        Grid.SetColumn(idA, 0);
        Grid.SetColumn(idB, 1);
        identities.Children.Add(idA);
        identities.Children.Add(idB);
        DockPanel.SetDock(identities, Dock.Top);
        dock.Children.Add(identities);

        var timeline = CreateTimeline(enlarged);
        dock.Children.Add(timeline.Root);
        outer.Child = dock;

        holder = new MatchSlotView
        {
            Root = outer,
            Header = header,
            PauseBtn = pauseBtn,
            ZoomOrReturnBtn = zoomBtn,
            ReplayBtn = replayBtn,
            SeatIdentities = new[] { idA, idB },
            Timeline = timeline
        };
        return holder;
    }

    private ChatTimelineView CreateTimeline(bool enlarged)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = enlarged ? 720 : double.PositiveInfinity
        };
        var emptyHint = new TextBlock
        {
            Text = "暂无发言",
            Foreground = MutedText,
            FontSize = enlarged ? 14 : 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0)
        };
        stack.Children.Add(emptyHint);
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = stack,
            MinHeight = 120
        };
        return new ChatTimelineView
        {
            Root = scroll,
            Stack = stack,
            EmptyHint = emptyHint,
            Enlarged = enlarged
        };
    }

    private void SyncMatchSlot(MatchSlotView view, FixtureViewState st)
    {
        view.CurrentFixtureId = st.FixtureId;
        var headerText = FormatHeader(st);
        view.Header.Text = headerText;
        _visibleHeaders.Add(headerText);

        bool paused = _coordinator?.IsFixturePaused(st.FixtureId) == true;
        bool terminal = IsTerminal(st);
        view.PauseBtn.Content = paused ? "继续" : "暂停";
        view.PauseBtn.IsEnabled = _coordinator != null && !terminal;

        bool hasReplay;
        lock (st.Gate) hasReplay = st.CompletedGame != null;
        view.ReplayBtn.IsEnabled = hasReplay;

        for (int seatIdx = 0; seatIdx < 2; seatIdx++)
        {
            bool active;
            lock (st.Gate) active = st.ActiveSeat == seatIdx;
            string identityText = FormatSeatLabel(st, seatIdx) + (active ? " · 正在行动" : "");
            view.SeatIdentities[seatIdx].Text = identityText;
            _visibleHeaders.Add(identityText);
        }

        SyncTimeline(view.Timeline, st);
        _visibleTimelines.Add(view.Timeline);
    }

    private void SyncTimeline(ChatTimelineView timeline, FixtureViewState st)
    {
        bool rebind;
        ChatMessage[] pending;
        int totalCount;
        // Snapshot the incremental messages and their count under one lock.
        lock (st.Gate)
        {
            var messages = st.Messages;
            totalCount = messages.Count;
            rebind = timeline.BoundFixtureId != st.FixtureId || totalCount < timeline.RenderedMessageCount;
            pending = rebind
                ? messages.ToArray()
                : messages.Skip(timeline.RenderedMessageCount).ToArray();
        }

        if (!rebind && pending.Length == 0) return;

        double? targetOffset;
        if (rebind)
        {
            if (timeline.BoundFixtureId != null)
                timeline.Positions[timeline.BoundFixtureId] = IsAtBottom(timeline.Root) ? null : timeline.Root.VerticalOffset;
            targetOffset = timeline.Positions.TryGetValue(st.FixtureId, out var saved) ? saved : null;
            timeline.Stack.Children.Clear();
            timeline.RenderedRounds.Clear();
            timeline.BoundFixtureId = st.FixtureId;
            timeline.RenderedMessageCount = 0;
            timeline.EmptyHint.Visibility = Visibility.Visible;
            timeline.Stack.Children.Add(timeline.EmptyHint);
        }
        else
        {
            targetOffset = IsAtBottom(timeline.Root) ? null : timeline.Root.VerticalOffset;
        }

        foreach (var msg in pending)
        {
            if (timeline.RenderedRounds.Add(msg.DialogueRound))
            {
                timeline.Stack.Children.Add(CreateRoundDivider(msg.DialogueRound, timeline.Enlarged));
            }
            AddChatBubble(timeline, msg);
        }

        if (pending.Length > 0)
            timeline.EmptyHint.Visibility = Visibility.Collapsed;
        timeline.RenderedMessageCount = totalCount;

        RestoreTimelinePosition(timeline, st, targetOffset, rebind);
    }

    private void RestoreTimelinePosition(ChatTimelineView timeline, FixtureViewState st, double? targetOffset, bool rebind)
    {
        void Restore()
        {
            if (targetOffset.HasValue) timeline.Root.ScrollToVerticalOffset(targetOffset.Value);
            else timeline.Root.ScrollToEnd();
        }

        Restore();
        // The ScrollViewer template may not exist yet on first zoom, and the new
        // extent may only appear after layout on the first overflow. Retry once
        // only while this binding and fixture instance are still current.
        if (rebind || !targetOffset.HasValue)
        {
            double baseline = timeline.Root.VerticalOffset;
            timeline.Root.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (timeline.BoundFixtureId != st.FixtureId) return;
                if (!_fixtureStates.TryGetValue(st.FixtureId, out var current) || !ReferenceEquals(st, current)) return;
                if (Math.Abs(timeline.Root.VerticalOffset - baseline) >= 0.5) return;
                Restore();
            });
        }
    }

    private static TextBlock CreateRoundDivider(int round, bool enlarged) => new()
    {
        Text = $"第 {round} 轮",
        FontSize = enlarged ? 13 : 11,
        Foreground = MutedText,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 6, 0, 2)
    };

    private static void AddChatBubble(ChatTimelineView timeline, ChatMessage msg)
    {
        int seatIdx = msg.SeatIndex;
        double bodyFont = timeline.Enlarged ? 16 : 14;
        var bubble = new Border
        {
            Background = seatIdx == 0 ? SeatABg : SeatBBg,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 4, 7, 4),
            Margin = timeline.Enlarged
                ? new Thickness(0, 2, 0, 2)
                : new Thickness(seatIdx == 0 ? 0 : 16, 2, seatIdx == 0 ? 16 : 0, 2),
            HorizontalAlignment = seatIdx == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            MaxWidth = timeline.Enlarged ? 560 : 300
        };
        var content = new DockPanel { LastChildFill = true };
        var mark = new TextBlock
        {
            Text = seatIdx == 0 ? "甲" : "乙",
            FontSize = bodyFont - 1,
            FontWeight = FontWeights.SemiBold,
            Foreground = seatIdx == 0 ? SeatAFg : SeatBFg,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        DockPanel.SetDock(mark, Dock.Left);
        content.Children.Add(mark);
        var body = new TextBlock
        {
            Text = msg.Text,
            FontSize = bodyFont,
            Foreground = BodyText,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left
        };
        content.Children.Add(body);
        bubble.Child = content;
        timeline.Stack.Children.Add(bubble);
    }

    private static string RenderedText(ChatTimelineView timeline) =>
        string.Join(Environment.NewLine, timeline.Stack.Children.OfType<Border>().Select(bubble =>
        {
            var dock = (DockPanel)bubble.Child;
            var texts = dock.Children.OfType<TextBlock>().ToArray();
            return (texts[0].Text == "甲" ? "甲：" : "乙：") + texts[1].Text;
        }));

    private void SyncReplayView()
    {
        if (_replayView == null)
        {
            var dock = new DockPanel();
            var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _replayNav = new RoundBar(_replayRounds, SyncReplayView);
            bar.Children.Add(_replayNav);

            _replayFilterBox = new ComboBox { Width = 90, Margin = new Thickness(0, 0, 6, 4) };
            string[] labels = ["全部", "猜测", "加赛", "错误", "得分"];
            string[] keys = ["all", "guess", "overtime", "error", "score"];
            foreach (var l in labels) _replayFilterBox.Items.Add(l);
            _replayFilterBox.SelectionChanged += (_, _) =>
            {
                if (_suppressFilterEvent || _replayFilterBox.SelectedIndex < 0) return;
                SetReplayFilter(keys[_replayFilterBox.SelectedIndex]);
            };
            bar.Children.Add(_replayFilterBox);
            bar.Children.Add(MakeBtn("关闭回放", (_, _) => { _replayFixtureId = null; _replayGame = null; RefreshView(); }, compact: true));
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);

            _replayConversation = new ConversationView();
            dock.Children.Add(new Border { Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), Padding = new Thickness(6), Child = _replayConversation });
            _replayView = dock;
        }
        _replayNav?.Sync();
        if (_replayFilterBox != null)
        {
            string[] keys = ["all", "guess", "overtime", "error", "score"];
            _suppressFilterEvent = true;
            _replayFilterBox.SelectedIndex = Math.Max(0, Array.IndexOf(keys, _replayFilter));
            _suppressFilterEvent = false;
        }
        _replayConversation?.Present(_replayRounds.Visible, true, _replayRounds.HasNext ? "点击“下一轮”查看匹配轮次。" : "没有匹配的记录");
    }

    internal void CheckSixSeatPanel()
    {
        static void Assert(bool ok, string msg)
        {
            if (!ok) throw new InvalidOperationException("LeagueWindow check failed: " + msg);
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "guanchao-g403-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Seat[] roster =
            [
                new("gpt-a", "GPT-甲", "GPT", "gpt-demo"),
                new("gpt-b", "GPT-乙", "GPT", "gpt-demo"),
                new("gem-a", "Gemini-甲", "Gemini", "gem-demo"),
                new("gem-b", "Gemini-乙", "Gemini", "gem-demo"),
                new("cld-a", "Claude-甲", "Claude", "cld-demo"),
                new("cld-b", "Claude-乙", "Claude", "cld-demo")
            ];
            var cfg = new LeagueRunConfig(
                roster,
                Enumerable.Repeat(new Launch("unused.exe", []), 6).ToArray(),
                MaxConcurrency: 3,
                Rounds: [1]);
            var schedule = League.Generate(roster, requireThreeMirrors: true);
            var coord = new LeagueCoordinator(cfg);
            LoadSchedule(schedule, coord);
            Measure(new Size(1240, 820));
            Assert(VisibleTimelineCount == 3, "expected 3 chat timelines in overview");
            Assert(VisibleHeaders.Count(h => h.StartsWith("甲", StringComparison.Ordinal) || h.StartsWith("乙", StringComparison.Ordinal)) == 6, "expected 6 seat identities in overview");

            var m1Round2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var m1Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var m2Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var m3Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int m1Says = 0;
            int m2Calls = 0;

            var runTask = LeagueRunner.RunAsync(cfg, coord, tempRoot, onProgress: ev =>
            {
                OnFixtureProgress(ev);
                if (ev.FixtureId == "R1-M2" && ev.Kind == "completed") m2Done.TrySetResult(true);
                if (ev.FixtureId == "R1-M3" && ev.Kind == "completed") m3Done.TrySetResult(true);
            }, customAsk: async (fx, seat, action, data, ct) =>
            {
                if (fx == "R1-M2") Interlocked.Increment(ref m2Calls);
                if (action == "seal") return JsonSerializer.SerializeToElement(new { number = 50 });
                if (action == "guess") return JsonSerializer.SerializeToElement(new { kind = "ge" });
                if (action == "note") return JsonSerializer.SerializeToElement(new { text = "gg" });
                if (action == "review") return JsonSerializer.SerializeToElement(new { ok = true });

                if (fx == "R1-M1")
                {
                    int n = Interlocked.Increment(ref m1Says);
                    if (n <= 3) return JsonSerializer.SerializeToElement(new { kind = "say", text = $"m1-say-{n}" });
                    if (n == 4)
                    {
                        m1Round2.TrySetResult(true);
                        await m1Gate.Task;
                        return JsonSerializer.SerializeToElement(new { kind = "say", text = "m1-round2-2" });
                    }
                }
                var fam = JsonSerializer.SerializeToElement(data).GetProperty("families")[0].GetString();
                return JsonSerializer.SerializeToElement(new { kind = "guess", text = fam });
            });

            Assert(m1Round2.Task.Wait(TimeSpan.FromSeconds(5)), "R1-M1 reached dialogue round 2");
            Assert(m2Done.Task.Wait(TimeSpan.FromSeconds(5)) && m3Done.Task.Wait(TimeSpan.FromSeconds(5)), "R1-M2 & R1-M3 completed independently");
            RefreshView();

            // Header must distinguish schedule round 1 vs dialogue round 2.
            Assert(VisibleHeaders[0].Contains("赛程第 1 轮") && VisibleHeaders[0].Contains("对话第 2 轮"), "header distinguishes schedule vs dialogue round");
            // Audience view with default Option A (revealCompleted=true):
            // unfinished R1-M1 hides real names, completed R1-M2 reveals real names.
            var textBefore = string.Join(" ", VisibleHeaders.Take(3)) + " " + RenderedText(_visibleTimelines[0]);
            Assert(!textBefore.Contains("GPT-甲"), "audience header hides unfinished match real name");
            Assert(VisibleHeaders.Any(h => h.Contains("Gemini-甲")), "R1 Option A reveals completed match identity");

            // Switch to Option B (revealCompleted=false): audience overview keeps completed matches anonymous too.
            SetRevealCompleted(false);
            Assert(!VisibleHeaders.Any(h => h.Contains("Gemini-甲")) && !VisibleHeaders.Any(h => h.Contains("GPT-甲")), "R1 Option B hides completed match identity in audience view");

            // Judge view reveals both regardless of revealCompleted.
            SetJudgeView(true);
            Assert(VisibleHeaders.Any(h => h.Contains("GPT-甲")) && VisibleHeaders.Any(h => h.Contains("Gemini-甲")), "judge view reveals real names");

            // Restore defaults (audience view + Option A).
            SetJudgeView(false);
            SetRevealCompleted(true);
            Assert(!VisibleHeaders.Any(h => h.Contains("GPT-甲")), "audience reset hides unfinished real name");

            // Zoom R1-M1 without pausing siblings.
            ZoomFixture("R1-M1");
            Assert(ZoomedFixtureId == "R1-M1" && VisibleTimelineCount == 1, "zoom renders 1 timeline");
            Assert(VisibleHeaders.Count(h => h.StartsWith("甲", StringComparison.Ordinal) || h.StartsWith("乙", StringComparison.Ordinal)) == 2, "zoom renders 2 seat identities");
            Assert(!coord.IsFixturePaused("R1-M2") && !coord.IsFixturePaused("R1-M3"), "zoom does not pause others");

            // Switch displayed schedule round while R1-M1 is still active.
            SelectScheduleRound(2);
            Assert(DisplayScheduleRound == 2 && VisibleHeaders.Where(h => h.StartsWith("赛程第", StringComparison.Ordinal)).All(h => h.Contains("赛程第 2 轮")), "round switch updates display");
            Assert(!coord.IsFixturePaused("R1-M1"), "round switch does not pause R1-M1");

            // Open completed R1-M2 replay while R1-M1 is still blocked on m1Gate -> zero extra model calls.
            int callsBeforeReplay = Volatile.Read(ref m2Calls);
            ExitZoomAndReplay();
            OpenFixtureReplay("R1-M2");
            Assert(ReplayFixtureId == "R1-M2", "replay opened");
            Assert(!CurrentReplayText.Contains("Gemini-甲"), "audience replay hides identity before the first round");
            ReplayStep(1);
            Assert(CurrentReplayText.Contains("Gemini-甲") && CurrentReplayText.Contains("Claude-乙"), "one round reveals both decisions");
            ReplayStep(-1);
            Assert(!CurrentReplayText.Contains("Gemini-甲"), "round back hides result");
            ReplayToggleAll();
            Assert(CurrentReplayText.Contains("Gemini-甲") && CurrentReplayText.Contains("Claude-乙"), "replay reveals identity at end");
            SetReplayFilter("guess");
            Assert(Volatile.Read(ref m2Calls) == callsBeforeReplay, "replay invokes zero model calls");

            // R7: Replay viewer control instance stays stable across background progress events.
            var replayBoxBefore = _replayConversation;
            Assert(replayBoxBefore != null, "replay box created");
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "acting", 2, 0, "turn"));
            Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert(ReferenceEquals(replayBoxBefore, _replayConversation), "conversation not recreated by background refresh");

            // R6: Receiving say clears stale active action indicator.
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", 2, 0, "cleared-action"));

            // Release R1-M1 while replay is open -> completes without being blocked.
            m1Gate.TrySetResult(true);
            var leagueRes = runTask.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(!leagueRes.HasErrors && leagueRes.Fixtures.All(f => f.Error == null), "R1-M1 completed while replay open");

            // R3: Terminal fixture cannot be paused.
            TogglePause("R1-M2");
            Assert(!coord.IsFixturePaused("R1-M2"), "R3 terminal fixture cannot be paused");

            // R2: Status notice survives RefreshView.
            _statusNotice = "联赛完成（共 3 场，峰值并发 3）";
            ExitZoomAndReplay();
            SelectScheduleRound(1);
            RefreshView();
            Assert(_banner.Text.Contains("联赛完成（共 3 场"), "R2 status notice preserved on RefreshView");
            Assert(VisibleHeaders.Where(h => h.StartsWith("赛程第", StringComparison.Ordinal)).All(h => h.Contains("已完成")), "all round 1 matches show completed");
            Assert(!VisibleHeaders.Any(h => h.Contains("正在行动")), "R6 no stale active action");
            Assert(_visibleTimelines.Any(t => RenderedText(t).Contains("m1-round2-2")), "R1-M1 dialogue rendered");

            // G40.5/G40.6: Overview & zoomed timeline scroll preservation, follow-bottom, and zero identity residue.
            for (int r = 1; r <= 50; r++)
            {
                OnFixtureProgress(new FixtureProgressEvent("R1-M2", 1, 2, "", 0, "say", r, 0, $"m2-scroll-line-{r}"));
                OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", r, 0, $"m1-scroll-line-{r}"));
            }
            RefreshView();
            _overviewGrid!.Measure(new Size(1200, 680));
            _overviewGrid.Arrange(new Rect(0, 0, 1200, 680));
            _overviewGrid.UpdateLayout();

            var m1Box = _visibleTimelines[0].Root;
            var m2Box = _visibleTimelines[1].Root;
            Assert(m2Box.ExtentHeight > m2Box.ViewportHeight + 100, "G40.5 m2Box is scrollable");
            Assert(m1Box.ExtentHeight > m1Box.ViewportHeight + 100, "G40.5 m1Box is scrollable");

            // Scroll completed R1-M2 to a middle reading position.
            double m2Mid = Math.Max(30, (m2Box.ExtentHeight - m2Box.ViewportHeight) * 0.4);
            m2Box.ScrollToVerticalOffset(m2Mid);
            m2Box.UpdateLayout();
            double m2TargetOffset = m2Box.VerticalOffset;
            Assert(m2TargetOffset > 0 && !IsAtBottom(m2Box), "G40.5 m2Box scrolled to middle");

            // Scroll active R1-M1 to bottom (follow mode).
            m1Box.ScrollToEnd();
            m1Box.UpdateLayout();
            Assert(IsAtBottom(m1Box), "G40.5 m1Box initially at bottom");

            // R1-M1 progresses -> R1-M2 keeps exact timeline instance & offset; R1-M1 stays at bottom!
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", 51, 0, "m1-scroll-line-51"));
            RefreshView();
            _overviewGrid.UpdateLayout();
            Assert(ReferenceEquals(m2Box, _visibleTimelines[1].Root), "G40.5 overview R1-M2 timeline reused");
            Assert(Math.Abs(_visibleTimelines[1].Root.VerticalOffset - m2TargetOffset) < 1.0, "G40.5 overview R1-M2 scroll offset preserved");
            Assert(ReferenceEquals(m1Box, _visibleTimelines[0].Root) && IsAtBottom(_visibleTimelines[0].Root), "G40.5 overview R1-M1 followed bottom");

            // Scroll R1-M1 up to middle -> new message on R1-M1 preserves its own scrolled-up offset!
            double m1Mid = Math.Max(30, (m1Box.ExtentHeight - m1Box.ViewportHeight) * 0.35);
            m1Box.ScrollToVerticalOffset(m1Mid);
            m1Box.UpdateLayout();
            double m1SavedOffset = m1Box.VerticalOffset;
            Assert(m1SavedOffset > 0 && !IsAtBottom(m1Box), "G40.5 m1Box scrolled up");
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", 52, 0, "m1-scroll-line-52"));
            RefreshView();
            _overviewGrid.UpdateLayout();
            Assert(Math.Abs(_visibleTimelines[0].Root.VerticalOffset - m1SavedOffset) < 1.0, "G40.5 overview R1-M1 scrolled-up offset preserved");

            // Zoomed view: scroll preservation on R1-M2 while R1-M1 updates.
            ZoomFixture("R1-M2");
            _zoomedSlot!.Root.Measure(new Size(1200, 680));
            _zoomedSlot.Root.Arrange(new Rect(0, 0, 1200, 680));
            _zoomedSlot.Root.UpdateLayout();
            var m2ZoomBox = _visibleTimelines[0].Root;
            Assert(m2ZoomBox.ExtentHeight > m2ZoomBox.ViewportHeight + 100, "G40.5 zoomed m2Box is scrollable");
            double m2ZoomMid = Math.Max(30, (m2ZoomBox.ExtentHeight - m2ZoomBox.ViewportHeight) * 0.4);
            m2ZoomBox.ScrollToVerticalOffset(m2ZoomMid);
            m2ZoomBox.UpdateLayout();
            double m2ZoomOffset = m2ZoomBox.VerticalOffset;
            Assert(m2ZoomOffset > 0 && !IsAtBottom(m2ZoomBox), "G40.5 zoomed m2Box scrolled to middle");
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", 53, 0, "m1-scroll-line-53"));
            RefreshView();
            _zoomedSlot.Root.UpdateLayout();
            Assert(ReferenceEquals(m2ZoomBox, _visibleTimelines[0].Root), "G40.5 zoomed R1-M2 timeline reused");
            Assert(Math.Abs(_visibleTimelines[0].Root.VerticalOffset - m2ZoomOffset) < 1.0, "G40.5 zoomed R1-M2 scroll preserved");

            // Zoomed view follow-bottom on active R1-M1.
            ZoomFixture("R1-M1");
            _zoomedSlot.Root.Measure(new Size(1200, 680));
            _zoomedSlot.Root.Arrange(new Rect(0, 0, 1200, 680));
            _zoomedSlot.Root.UpdateLayout();
            var m1ZoomBox = _visibleTimelines[0].Root;
            m1ZoomBox.ScrollToEnd();
            m1ZoomBox.UpdateLayout();
            OnFixtureProgress(new FixtureProgressEvent("R1-M1", 1, 1, "", 0, "say", 54, 0, "m1-scroll-line-54"));
            RefreshView();
            _zoomedSlot.Root.UpdateLayout();
            Assert(IsAtBottom(_visibleTimelines[0].Root), "G40.5 zoomed R1-M1 follows bottom");

            // Perspective toggle zero identity residue in both zoomed and overview views.
            SetRevealCompleted(false);
            SetJudgeView(true);
            Assert(VisibleHeaders.Any(h => h.Contains("GPT-甲")), "G40.5 zoomed judge shows identity");
            SetJudgeView(false);
            Assert(!VisibleHeaders.Any(h => h.Contains("GPT-甲")), "G40.5 zoomed anonymous clears identity");
            ExitZoomAndReplay();
            Assert(!VisibleHeaders.Any(h => h.Contains("GPT-甲")) && !VisibleHeaders.Any(h => h.Contains("Gemini-甲")), "G40.5 overview anonymous clears identity");
            _overviewGrid.UpdateLayout();
            Assert(Math.Abs(_visibleTimelines[1].Root.VerticalOffset - m2TargetOffset) < 1, "G40.5 zoom preserves independent overview position");
            SelectScheduleRound(2);
            int BubbleCount(ChatTimelineView t) => t.Stack.Children.OfType<Border>().Count();
            (int Round, int SeatIndex, string Text)[] ReadBubbles(ChatTimelineView t)
            {
                var list = new List<(int Round, int SeatIndex, string Text)>();
                int round = 0;
                foreach (var child in t.Stack.Children)
                {
                    if (child is TextBlock tb && tb.Text.StartsWith("第 ") && tb.Text.EndsWith(" 轮"))
                    {
                        if (int.TryParse(tb.Text[2..^2].Trim(), out var r)) round = r;
                    }
                    else if (child is Border bubble && bubble.Child is DockPanel dock)
                    {
                        var texts = dock.Children.OfType<TextBlock>().ToArray();
                        if (texts.Length >= 2)
                            list.Add((round, texts[0].Text == "甲" ? 0 : 1, texts[1].Text));
                    }
                }
                return list.ToArray();
            }
            _overviewGrid.UpdateLayout();
            Assert(_visibleTimelines.All(t => BubbleCount(t) == 0), "G40.5 no transcript leaked to another round");
            SelectScheduleRound(1);
            _overviewGrid.UpdateLayout();
            Assert(Math.Abs(_visibleTimelines[1].Root.VerticalOffset - m2TargetOffset) < 1, "G40.5 round trip restores reading position");
            Assert(RenderedText(_visibleTimelines[0]).Split("m1-scroll-line-54").Length == 2, "G40.5 queued line rendered once");

            // G40.6: rendered message order, non-say filtering, idempotence, and cross-match isolation.
            int m3Before = BubbleCount(_visibleTimelines[2]);
            Assert(m3Before == 0, "G40.6 match 3 starts without public messages");
            OnFixtureProgress(new FixtureProgressEvent("R1-M3", 1, 3, "", 1, "say", 1, 0, "乙先说"));
            OnFixtureProgress(new FixtureProgressEvent("R1-M3", 1, 3, "", 0, "state", 1, 0, "state-leak"));
            OnFixtureProgress(new FixtureProgressEvent("R1-M3", 1, 3, "", 0, "say", 1, 0, "甲回复"));
            OnFixtureProgress(new FixtureProgressEvent("R1-M3", 1, 3, "", 0, "guess", 1, 0, "guess-leak"));
            OnFixtureProgress(new FixtureProgressEvent("R1-M3", 1, 3, "", 1, "say", 2, 0, "跨轮乙再说"));
            RefreshView();
            var m3Timeline = _visibleTimelines[2];
            var added = ReadBubbles(m3Timeline).Skip(m3Before).ToArray();
            Assert(added.Length == 3, "G40.6 only valid say messages rendered");
            Assert(added[0].SeatIndex == 1 && added[0].Text == "乙先说", "G40.6 乙 can speak first");
            Assert(added[1].SeatIndex == 0 && added[1].Text == "甲回复", "G40.6 甲 reply follows receive order");
            Assert(added[2].SeatIndex == 1 && added[2].Round == 2 && added[2].Text == "跨轮乙再说", "G40.6 cross-round 乙 message order");
            var m3Titles = m3Timeline.Stack.Children.OfType<TextBlock>().Where(tb => tb.Text.StartsWith("第 ") && tb.Text.EndsWith(" 轮")).ToArray();
            Assert(m3Titles.Length == 2, "G40.6 exactly two round titles");
            Assert(m3Titles.Count(tb => tb.Text == "第 1 轮") == 1, "G40.6 round 1 title once");
            Assert(m3Titles.Count(tb => tb.Text == "第 2 轮") == 1, "G40.6 round 2 title once");
            Assert(m3Titles.All(tb => tb.HorizontalAlignment == HorizontalAlignment.Center), "G40.6 round titles centered");
            Assert(!RenderedText(m3Timeline).Contains("state-leak") && !RenderedText(m3Timeline).Contains("guess-leak"), "G40.6 non-say messages do not leak");
            RefreshView();
            Assert(BubbleCount(_visibleTimelines[2]) == m3Before + 3, "G40.6 refresh does not duplicate rendered messages");
            SelectScheduleRound(2);
            SelectScheduleRound(1);
            _overviewGrid.UpdateLayout();
            Assert(BubbleCount(_visibleTimelines[2]) == m3Before + 3, "G40.6 messages survive round switch");
            Assert(!RenderedText(_visibleTimelines[1]).Contains("乙先说"), "G40.6 messages do not leak to another match");
            Assert(!RenderedText(_visibleTimelines[2]).Contains("m1-scroll-line-54"), "G40.6 other match messages do not leak in");

            LoadSchedule(League.Generate(roster, requireThreeMirrors: true), new LeagueCoordinator(cfg));
            Assert(_visibleTimelines.All(t => BubbleCount(t) == 0), "G40.5 new league clears messages");
            SetRevealCompleted(true);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }
}
