using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ArenaProtocol;
using Guanchao.Events;

namespace Guanchao.Arena;

// Only this process reads a match ledger. Task clients get no transcript or
// result, and the spectator view has no credentials, seat controls or judge mode.
internal sealed record PublicReplay(PublicProgress Info, MatchItem[] Story, MatchItem[] Ending, string? Explanation)
{
    internal static PublicReplay? Read(string home, string generation, string id, int seen = 0)
    {
        AudienceLink.Require(home, generation);
        var info = PublicProgress.Read(home, generation, id);
        if (info.Sequence < seen) throw new InvalidDataException();
        if (info.Sequence == seen) return null;
        var path = MatchHost.PathFor(id, Path.Combine(home, ".local", "Matches"));
        PublicProgress.CheckPath(path);
        // Ledger files are replaced atomically. Never acquire a write lock to watch.
        var game = MatchHost.Read(path);
        if (game.MatchId != id || game.Stage != info.Stage || (game.Events.LastOrDefault()?.Round ?? 0) != info.Round ||
            (info.State == "done" && (game.Points == null || game.Error != null || game.Pending != null)))
            throw new InvalidDataException();
        var snapshot = game with { Pending = null, Skipped = [], Error = null, Points = info.Terminal ? game.Points : null };
        var items = Archive.Timeline(snapshot, judge: false);
        var story = items.Where(i => i is not (ResultItem or NotesItem)).ToArray();
        var ending = items.Where(i => i is ResultItem or NotesItem).ToArray();
        var result = ending.OfType<ResultItem>().SingleOrDefault();
        AudienceLink.Require(home, generation);
        return new(info, story, ending, result == null ? null : Explain(snapshot, result));
    }

    // Explain the published decision. Do not re-run the scoring engine or edit totals.
    static string Explain(Game game, ResultItem result)
    {
        var actions = game.Events.Where(x => x.Kind is "pass" or "guess").TakeLast(2).ToArray();
        string reason = "按原局记录显示。";
        if (actions.Length == 2 && actions[0].Seat != actions[1].Seat)
        {
            if (result.Left.Correct == true && result.Right.Correct == true)
                reason = $"两人都猜中，{"甲乙"[actions[0].Seat]}先提交，后提交的一方少得 0.5 分。";
            else if (result.Left.Correct == true || result.Right.Correct == true)
                reason = "只有一方猜中，猜中者获得本阶段的全部分值。";
            else if (actions.All(x => x.Kind == "pass"))
                reason = "两次加赛后，双方连续两次在最终判定弃权，各扣 0.5 分。";
            else if (actions.Any(x => x.Kind == "pass"))
                reason = game.Stage == 0 ? "猜错的一方不得分，弃权方得 1 分。" : "加赛中一方猜错，弃权方得 0.2 分。";
            else reason = "两人都猜错，本场均不得分。";
        }
        var phase = game.Stage == 0 ? "常规" : $"第 {game.Stage} 次加赛";
        return $"{phase}第 {result.Round} 轮   ·   {reason}\n甲 {result.Left.Choice}，{result.Left.Points:0.#} 分。乙 {result.Right.Choice}，{result.Right.Points:0.#} 分。仅展示原局判定，更正后的累计分请到竞技场查看。";
    }
}

internal sealed class PublicWatch : Window
{
    ProgressSubscription? progress;
    AudienceSignals? files;
    readonly CancellationTokenSource stop = new();
    int queued;
    bool again;
    internal int Seen => replay?.Info.Sequence ?? 0;
    internal bool Revealed => revealed;
    internal event Action? Updated;
    internal void ClickReveal() => reveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    internal int AtRound => cursor.Round;
    readonly RoundCursor cursor = new();
    readonly ConversationView view = new(16);
    readonly TextBlock status = ArenaStyle.Label("正在读取公开进度…", 15, ArenaStyle.Teal, true);
    readonly TextBlock rule = ArenaStyle.Label("", 14);
    readonly RoundBar navigation;
    readonly Button reveal;
    readonly string home, generation, id;
    bool reading, closed, revealed;
    PublicReplay? replay;

    internal PublicWatch(string home, string generation, string id)
    {
        this.home = home;
        this.generation = generation;
        this.id = id;
        Title = "观潮竞技场 · 观众席";
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Background = ArenaStyle.Canvas;
        Width = 920; Height = 700; MinWidth = 610; MinHeight = 420;
        var root = new DockPanel { Margin = new Thickness(18) };
        var top = new StackPanel();
        var row = new DockPanel();
        reveal = ArenaStyle.Button("揭晓结果与判定", (_, _) =>
        {
            if (replay == null || PublicProgress.Active(home) != generation) { Clear(); return; }
            revealed = !revealed;
            cursor.Load(revealed ? [..replay.Story, ..replay.Ending] : replay.Story);
            if (revealed) cursor.Seek(int.MaxValue);
            Draw();
        });
        DockPanel.SetDock(reveal, Dock.Right);
        row.Children.Add(reveal);
        row.Children.Add(status);
        top.Children.Add(row);
        rule.Margin = new Thickness(0, 8, 0, 8);
        top.Children.Add(rule);
        navigation = new RoundBar(cursor, Draw) { Margin = new Thickness(0, 8, 0, 8) };
        top.Children.Add(navigation);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(view);
        Content = root;
        Draw();
        Loaded += async (_, _) => {
            try {
                AudienceLink.Require(home,generation);
                files=new AudienceSignals(home,generation,key=>{ if(key=="" || key==id) Queue(); });
                if(!PublicProgress.Read(home,generation,id).Terminal)
                    progress=new ProgressSubscription(ProgressSubscription.Match(generation,id),OnSignal);
                await Refresh();
            } catch(Exception) {Clear();}
        };
        Closed += (_, _) => { closed=true; Detach(); stop.Dispose(); };
    }

    void OnSignal(string line)
    {
        if(line!=ProgressSubscription.Ready && line!=ProgressSubscription.Lost)
            try { PublicProgress.ParseSignal(line,generation,id,out _); }
            catch(Exception) {return;}
        Queue();
    }

    void Queue()
    {
        if(Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref queued,1)!=0)return;
        Dispatcher.BeginInvoke(new Action(async ()=>{
            Interlocked.Exchange(ref queued,0);
            await Refresh();
        }),DispatcherPriority.Background);
    }

    void Detach()
    {
        stop.Cancel();
        files?.Dispose(); files=null;
        progress?.Dispose(); progress=null;
    }

    void Clear()
    {
        replay = null;
        revealed = false;
        cursor.Load([]);
        status.Text = "公开进度不可用。请检查本机联动及原始对局，或重新打开观众席。";
        Draw();
    }

    internal async Task Refresh()
    {
        if (closed || stop.IsCancellationRequested) return;
        if (PublicProgress.Active(home)!=generation){Clear();Detach();return;}
        if (reading) {again=true;return;}
        reading = true;
        try
        {
            int seq = replay?.Info.Sequence ?? 0;
            var token=stop.Token;
            var current = await Task.Run(async () => {
                var budget=new RetryBudget(10000);
                for(;;)
                {
                    token.ThrowIfCancellationRequested();
                    try {return PublicReplay.Read(home,generation,id,seq);}
                    catch(Exception e) when (e is IOException or InvalidDataException)
                    {
                        if(PublicProgress.Active(home)!=generation || !await budget.Pause(token).ConfigureAwait(false))throw;
                    }
                }
            },token);
            if (closed || token.IsCancellationRequested) return;
            AudienceLink.Require(home,generation);
            if (current == null) return;
            if(current.Info.Terminal){progress?.Dispose();progress=null;}
            var position = cursor.Round;
            bool follow = (replay == null || !cursor.HasNext) && !current.Info.Terminal;
            replay = current;
            revealed = false;
            cursor.Load(current.Story);
            cursor.Seek(follow ? int.MaxValue : position);
            status.Text = current.Info.State switch
            {
                "done" => "本场已完赛，可按轮回放。结果和留言已隐藏。",
                "stopped" => "本场已中断，可回看已公开的轮次。",
                _ => "正在观战   ·   只显示观众可见的内容"
            };
            Draw();
        }
        catch (Exception) {
            if (!closed) {
                Clear();
                if(PublicProgress.Active(home)!=generation)Detach();
            }
        }
        finally {
            reading=false;
            if(again && !closed){again=false;Queue();}
        }
    }

    void Draw()
    {
        navigation.Sync();
        ArenaStyle.Show(reveal, replay?.Explanation != null);
        reveal.Content = revealed ? "隐藏结果并回到开局" : "揭晓结果与判定";
        if (replay?.Info.State == "done")
            status.Text = revealed ? "本场已完赛   ·   已揭晓" : "本场已完赛，可按轮回放。结果和留言已隐藏。";
        rule.Text = revealed ? replay?.Explanation : "";
        ArenaStyle.Show(rule, revealed);
        view.Present(cursor.Visible, true, replay == null ? "暂无公开内容" : "等待开局…");
        Updated?.Invoke();
    }
}
