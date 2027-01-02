using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using ArenaProtocol;
using static Guanchao.Arena.ArenaStyle;

namespace Guanchao.Arena;

// The setup panel is detached while a match is live. Neither identities nor file
// controls are present in the spectator or projection window during play.
internal sealed class MatchSetup : UserControl
{
    private readonly Window owner;
    private readonly KeyRing keys;
    private readonly Func<CardMatch, Task> play;
    private readonly string home;
    private readonly Selection?[] slots = new Selection?[2];
    private readonly Border[] panes = new Border[2];
    private readonly TextBlock hint = Label("", 14, Muted);
    private readonly TextBlock keyStatus = Label("", 13, Muted);
    private readonly Button start, swap;
    private readonly CheckBox link = new() { Content = "允许本机观战联动", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
    private readonly Button savePair, loadPair;
    private readonly TextBlock linkStatus = Label("", 13, Muted);
    private string PlayersFolder => Path.Combine(home, "Players");

    internal MatchSetup(Window owner, KeyRing ring, Func<CardMatch, Task> play, string? home = null)
    {
        this.owner = owner;
        this.play = play;
        this.home = home ?? PlayerCards.Home;
        keys = ring;
        var body = new StackPanel { Margin = new Thickness(26, 20, 26, 23), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 880 };
        var heading = new DockPanel();
        var sample = ArenaStyle.Button("试用离线示例", (_, _) => Demo());
        DockPanel.SetDock(sample, Dock.Right);
        heading.Children.Add(sample);
        heading.Children.Add(Label("安排一场对局", 25, Ink, true));
        body.Children.Add(heading);
        body.Children.Add(Label("两位选手轮流交谈，猜出对方的模型家族。导入只预览，确认开赛后才启动。", 14, Muted));
        var row = new Grid { Margin = new Thickness(0, 20, 0, 17) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 2; i++)
        {
            var side = i;
            var pane = panes[i] = new Border
            {
                Background = i == 0 ? TealWash : BlueWash, Padding = new Thickness(17, 16, 14, 14),
                CornerRadius = new CornerRadius(14), MinHeight = 226, AllowDrop = true,
                BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent
            };
            pane.DragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                pane.BorderBrush = side == 0 ? Teal : Blue;
                e.Handled = true;
            };
            pane.DragLeave += (_, _) => pane.BorderBrush = Brushes.Transparent;
            pane.Drop += (_, e) =>
            {
                pane.BorderBrush = Brushes.Transparent;
                if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files) Import(side, files[0]);
                else Error("每个席位一次只接收一个选手文件。");
                e.Handled = true;
            };
            Grid.SetColumn(pane, i * 2);
            row.Children.Add(pane);
        }
        swap = ArenaStyle.Button("换席", (_, _) => Swap());
        swap.Margin = new Thickness(4);
        swap.Padding = new Thickness(5);
        swap.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(swap, 1);
        row.Children.Add(swap);
        body.Children.Add(row);
        var foot = new DockPanel();
        start = ArenaStyle.Button("开始比赛", Start, true);
        start.MinHeight = 42; start.MinWidth = 126;
        start.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(start, Dock.Right);
        foot.Children.Add(start);
        foot.Children.Add(hint);
        body.Children.Add(foot);
        var status = new DockPanel { Margin = new Thickness(0, 22, 0, 0) };
        status.Children.Add(ArenaStyle.Button("密钥清单", (_, _) =>
        {
            new KeysWindow(keys) { Owner = owner }.ShowDialog();
            Render();
        }));
        status.Children.Add(keyStatus);
        body.Children.Add(status);
        var sharing = new WrapPanel { Margin = new Thickness(0, 10, 0, 3) };
        sharing.Children.Add(link);
        savePair = ArenaStyle.Button("保存当前对阵", (_, _) =>
        {
            try
            {
                AudienceLink.SavePair(this.home, PublicProgress.Active(this.home), Prepare());
                Render();
                linkStatus.Text = "已保存这两张公开选手卡。载入后仍需确认开赛，不保存密钥、启动参数或授权。";
            }
            catch (Exception e) { Error(Explain(e)); }
        });
        loadPair = ArenaStyle.Button("载入对阵", (_, _) => LoadPair(PublicProgress.Active(this.home)));
        sharing.Children.Add(savePair);
        sharing.Children.Add(loadPair);
        link.Click += (_, _) =>
        {
            try { AudienceLink.Configure(this.home, link.IsChecked == true); Render(); }
            catch (Exception) { Render(); Error("联动设置未能保存，请检查本机目录。"); }
        };
        body.Children.Add(sharing);
        body.Children.Add(linkStatus);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Render();
    }

    internal void LoadPair(string generation)
    {
        try
        {
            var cards = AudienceLink.LoadPair(home, generation);
            slots[0] = new(cards[0]);
            slots[1] = new(cards[1]);
            Render();
            linkStatus.Text = "已载入保存时的两张公开选手卡。请核对接入和费用，点击“开始比赛”后再确认。";
        }
        catch (Exception e)
        {
            slots[0] = slots[1] = null;
            Render();
            Error(Explain(e));
        }
    }

    internal void Demo()
    {
        slots[0] = new Selection(PlayerCards.Demo(0));
        slots[1] = new Selection(PlayerCards.Demo(1));
        Render();
    }

    internal bool Import(int side, string path)
    {
        try
        {
            var selected = PlayerCards.Read(path);
            PlayerCards.Resolve(selected, home);
            if (slots[1-side]?.Card.Id == selected.Card.Id)
                throw new InvalidDataException("两个席位不能使用同一个选手 ID。调换席位请点“换席”。");
            slots[side] = selected;
            Render();
            return true;
        }
        catch (Exception e)
        {
            slots[side] = null;
            Render();
            Error(Explain(e));
            return false;
        }
    }

    internal void Swap()
    {
        (slots[0], slots[1]) = (slots[1], slots[0]);
        Render();
    }

    private static string Explain(Exception e) => e is InvalidDataException ? e.Message : "读取失败，请检查本机文件和访问权限。";
    private void Error(string text) { hint.Text = text; hint.Foreground = Red; }
    private void Pick(int side)
    {
        var dlg = new OpenFileDialog
        {
            Title = $"为{"甲乙"[side]}席选择选手文件",
            Filter = "选手 JSON (*.player.json;*.json)|*.player.json;*.json",
            AddToRecent = false, RestoreDirectory = true
        };
        if (Directory.Exists(PlayersFolder)) dlg.InitialDirectory = PlayersFolder;
        if (dlg.ShowDialog(owner) == true) Import(side, dlg.FileName);
    }

    private void LocalPlayers(int side, Button sender)
    {
        var menu = new ContextMenu { PlacementTarget = sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        try
        {
            foreach (var file in Directory.EnumerateFiles(PlayersFolder, "*.player.json").Order())
            {
                var entry = new MenuItem { Header = Path.GetFileName(file)[..^".player.json".Length] };
                entry.Click += (_, _) => Import(side, file);
                menu.Items.Add(entry);
            }
            if (menu.Items.Count == 0) { Pick(side); return; }
            menu.IsOpen = true;
        }
        catch (Exception) { Error("无法打开本机选手目录，请点“导入文件”直接选择。"); }
    }

    internal void OpenHistory(Selection selection)
    {
        try
        {
            var viewer = PlayerCards.Resolve(selection, home).History ?? throw new InvalidDataException("此接入未提供私人记录查看器。");
            if (selection.Card.Adapter == "external" && MessageBox.Show(owner,
                $"将启动已安装的私人记录查看器。\n{viewer.Exe}\n是否继续？", "查看记忆", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var info = new ProcessStartInfo(viewer.Exe) { WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in viewer.Args) info.ArgumentList.Add(arg);
            using var child = Process.Start(info) ?? throw new IOException();
        }
        catch (Exception e) { Error(Explain(e)); }
    }

    private void RenderSlot(int side)
    {
        var selected = slots[side];
        var card = selected?.Card;
        var panel = new DockPanel();
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(ArenaStyle.Button(card == null ? "导入文件" : "更换文件", (_, _) => Pick(side)));
        if (Directory.Exists(PlayersFolder))
            buttons.Children.Add(ArenaStyle.Button("本机选手", (sender, _) => LocalPlayers(side, (Button)sender)));
        if (selected != null)
        {
            try
            {
                if (PlayerCards.Resolve(selected, home).History != null)
                    buttons.Children.Add(ArenaStyle.Button("记忆记录", (_, _) => OpenHistory(selected)));
            }
            catch (Exception) { /* Revalidation below replaces the launch action with a diagnostic. */ }
        }
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var info = new StackPanel();
        info.Children.Add(Label(side == 0 ? "甲席" : "乙席", 15, side == 0 ? Teal : Blue, true));
        var name = Label(card?.Name ?? "选择一名选手", 20, Ink, true);
        name.Margin = new Thickness(0, 10, 0, 5);
        info.Children.Add(name);
        if (card == null)
        {
            info.Children.Add(Label("可将单个 .player.json 拖到这里，也可直接浏览本机文件。", 14, Muted));
        }
        else
        {
            info.Children.Add(Label(card.Family + "   /   " + card.Model, 14));
            info.Children.Add(Label(card.Channel() + "    ·    ID  " + card.Id, 13, Muted));
        }
        panel.Children.Add(info);
        panes[side].Child = panel;
    }

    internal CardMatch Prepare()
    {
        if (slots[0] is not { } a || slots[1] is not { } b) throw new InvalidDataException("请先选好甲、乙两位选手。");
        var plan = PlayerCards.Pair(PlayerCards.Resolve(a, home), PlayerCards.Resolve(b, home));
        if (plan.Cards.Any(p => p.Adapter == "api"))
        {
            keys.Refresh();
            foreach (var api in plan.Cards.Where(p => p.Adapter == "api")) _ = keys.For(api);
        }
        return plan;
    }

    internal void Render()
    {
        RenderSlot(0); RenderSlot(1);
        ArenaStyle.Show(swap, slots.Any(s => s != null));
        bool ready = slots.All(s => s != null);
        hint.Foreground = Muted;
        hint.Text = "每份文件对应一名选手，换席不会交换积分和记忆。";
        if (ready)
        {
            try
            {
                var plan = Prepare();
                hint.Text = plan.Cards.All(s => s.IsDemo()) ? "离线示例已就绪，不连接模型。" :
                    "请核对两位选手的型号和接入方式。开赛前会再请你确认。";
                hint.Foreground = Teal;
            }
            catch (Exception e) { Error(Explain(e)); ready = false; }
        }
        keyStatus.Text = keys.Count == 0 && !keys.Remembered ? "仅 API 选手需要。订阅选手使用本机登录。" : keys.Status;
        ArenaStyle.Show(start, ready);
        var generation = PublicProgress.Active(home);
        link.IsChecked = generation != "";
        ArenaStyle.Show(savePair, ready && generation != "");
        ArenaStyle.Show(loadPair, PublicProgress.HasLineup(home, generation));
        linkStatus.Text = generation == "" ? "开启后本机助手可查看新单场的匿名进度，打开观战和回放。不会发送给外部服务。" :
            "仅共享新单场的编号、轮次和阶段。保存对阵会替换上次选择，关闭联动后旧对局不再显示。";
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        try
        {
            var snapshot = Prepare();
            if (MessageBox.Show(owner, snapshot.ConfirmText(), "核对选手并开赛", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var final = Prepare();
            if (final.Hash != snapshot.Hash) throw new InvalidDataException("接入配置已变更，请重新核对。");
            await play(final);
        }
        catch (Exception ex) { Error(Explain(ex)); }
    }
}
