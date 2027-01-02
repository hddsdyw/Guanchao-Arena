using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ArenaProtocol;
using Guanchao.Events;
using System.Collections.Concurrent;
using System.Windows.Threading;

namespace Guanchao.Arena;

internal static class AudienceChecks
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("public spectator: " + name);
    }

    static void Reject(Action action, string name)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException or IOException) { return; }
        throw new InvalidOperationException("unexpected spectator access: " + name);
    }

    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("arena-public-");
        try { CheckFiles(root.FullName); }
        finally { root.Delete(true); }
    }

    static void CheckFiles(string home)
    {
        string id = Guid.NewGuid().ToString("N");
        var game = new Game(id, [PlayerCards.Demo(0).Identity(), PlayerCards.Demo(1).Identity()],
            MatchHost.DefaultFamilies, "R01-R15.v1", "private-config");
        Check(PublicProgress.Active(home) == "" && AudienceLink.Begin(home, game) == null &&
            !Directory.Exists(PublicProgress.Folder(home)), "default off");
        AudienceLink.Configure(home, true);
        string generation = PublicProgress.Active(home);
        Check(PublicProgress.Token(generation) && !PublicProgress.HasLineup(home, generation), "no implicit lineup");
        File.WriteAllText(Path.Combine(home,"Guanchao.Arena.exe"), "not executable");
        var keysFile = Path.Combine(home, "mock-keys.txt");
        using var ring = new KeyRing(keysFile);
        bool started = false;
        var setup = new MatchSetup(new Window(), ring, _ => { started = true; return Task.CompletedTask; }, home);
        setup.Demo();
        var plan = setup.Prepare();
        AudienceLink.SavePair(home, generation, plan);
        var stored = Path.Combine(home, ".local", "Lineup-v1.json");
        var before = File.ReadAllText(stored);
        Check(!before.Contains(".exe") && !before.Contains("uthoriz") && !before.Contains("ource") &&
            !before.Contains("key", StringComparison.OrdinalIgnoreCase) && !before.Contains(plan.Hash), "no launch data or permission");
        setup.Swap();
        setup.LoadPair(generation);
        Check(!started && setup.Prepare().Hash == plan.Hash && plan.ConfirmText().Contains("不连接模型"), "load only");
        var api = new PlayerCard(PlayerCard.Version,"test", "测试", "GPT", "test-v1", "api", "https://example.invalid/v1/chat/completions");
        var paid = PlayerCards.Pair(PlayerCards.Resolve(new(api), home), PlayerCards.Resolve(new(plan.Cards[1]), home));
        Check(paid.ConfirmText().Contains("计费") && paid.ConfirmText().Contains(api.Endpoint!), "fee and destination");
        File.WriteAllText(stored, before.Insert(1,"\"key\":\"not-allowed\","));
        Reject(() => AudienceLink.LoadPair(home, generation), "unsupported lineup field");
        File.WriteAllText(stored, before);
        Reject(() => PublicProgress.EventPath(home, generation, @"..\bad"), "path injection");
        Reject(() => PublicProgress.EventPath(home, "..", id), "generation injection");
        var link = AudienceLink.Begin(home, game)!;
        var file = PublicProgress.EventPath(home, generation, id);
        var raw = File.ReadAllText(file);
        Check(PublicProgress.Decode(raw, id).Round == 0, "initial round");
        Reject(() => PublicProgress.Decode(raw + "|private", id), "extra fields");
        Reject(() => PublicProgress.Decode(raw, Guid.NewGuid().ToString("N")), "different id");
        var matches = Directory.CreateDirectory(Path.Combine(home, ".local", "Matches"));
        var ledger = MatchHost.PathFor(id, matches.FullName);
        void Save() => File.WriteAllText(ledger, JsonSerializer.Serialize(game, MatchHost.Json));
        game.Events.Add(new(1, 0, "guess", "GPT", 3));
        game.Pending = "turn/1/do-not-publish";
        Save();
        link.Publish(game);
        var first = PublicReplay.Read(home,generation,id)!;
        Check(first.Story is [DecisionItem { Choice: null }] && first.Ending.Length == 0 && first.Explanation == null, "sealed decision");
        Check(PublicReplay.Read(home,generation,id,first.Info.Sequence) == null, "duplicate");
        game.Events.Add(new(1, 1, "guess", "GPT", 3));
        game.Pending = null;
        game.Points = [0,10];
        game.Notes = ["first-note", "second-note"];
        game.Reviewed = [true,true];
        Save();
        link.Publish(game);
        Check(PublicReplay.Read(home,generation,id)!.Ending.Length == 0, "hidden while live");
        link.Publish(game, true);
        var original = File.ReadAllBytes(ledger);
        var last = PublicReplay.Read(home,generation,id)!;
        Check(last.Story.All(i => i is DecisionItem { Choice:null }) && last.Ending is
            [ResultItem { Left.Points:0, Right.Points:1 }, NotesItem] && last.Explanation!.Contains("只有一方"), "explicit ending");
        Check(File.ReadAllBytes(ledger).SequenceEqual(original) && matches.GetFiles().Length == 1, "no ledger writes");
        var audience = new PublicWatch(home, generation, id) {Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        audience.Show();
        AwaitView(audience,()=>audience.Seen==last.Info.Sequence && !audience.Revealed);
        audience.ClickReveal();
        Check(audience.Revealed,"spectator explicit reveal");
        raw = File.ReadAllText(file);
        Check(raw == last.Info.Encode() && !new[] {"GPT","Gemini","望川","private","note","do-not-publish"}.Any(raw.Contains), "anonymous progress");
        AudienceLink.Configure(home, false);
        AwaitView(audience,()=>audience.Seen==0 && !audience.Revealed);
        audience.Close();
        Reject(() => PublicReplay.Read(home,generation,id), "disabled");
        Reject(() => AudienceLink.LoadPair(home,generation), "disabled lineup");
        AudienceLink.Configure(home, true);
        var next = PublicProgress.Active(home);
        link.Publish(game, true);
        Check(next != generation && File.ReadAllText(file) == raw && !File.Exists(PublicProgress.EventPath(home,next,id))
            && AudienceLink.Begin(home,game,true) == null, "no backfill");
        Reject(() => AudienceLink.LoadPair(home,next), "stale lineup");
        Reject(() => PublicReplay.Read(home,generation,id), "stale viewer");
        setup.LoadPair(generation);
        Reject(() => setup.Prepare(), "no fallback to previously selected cards");
        CheckScrubbing(home, next);
        CheckEngine(home, next, plan);
    }

    static void CheckScrubbing(string home, string generation)
    {
        string id = Guid.NewGuid().ToString("N");
        var game = new Game(id, [PlayerCards.Demo(0).Identity(), PlayerCards.Demo(1).Identity()],
            MatchHost.DefaultFamilies, "R01-R15.v1", "offline");
        string path = MatchHost.PathFor(id, Path.Combine(home, ".local", "Matches"));
        void Save()
        {
            File.WriteAllText(path + ".new", JsonSerializer.Serialize(game, MatchHost.Json));
            File.Move(path + ".new", path, true);
        }
        Save();
        var link = AudienceLink.Begin(home, game)!;
        var viewer = new PublicWatch(home, generation, id) { Opacity=0, ShowInTaskbar=false, ShowActivated=false };
        void AddRound(int round)
        {
            for (int seat=0; seat<2; seat++)
                game.Events.Add(new(round, seat, "say", "test", 4));
            Save();
            link.Publish(game);
        }
        int Sequence() => PublicProgress.Read(home, generation, id).Sequence;
        try
        {
            viewer.Show();
            int seq = Sequence();
            AwaitView(viewer, () => viewer.Seen == seq);
            // No dispatcher turn between these writes. A coalesced event must take us to the latest round.
            AddRound(1);
            AddRound(2);
            AddRound(3);
            seq = Sequence();
            AwaitView(viewer, () => viewer.Seen == seq && viewer.AtRound == 3);
            var top = ((DockPanel)viewer.Content).Children.OfType<StackPanel>().Single();
            var bar = top.Children.OfType<RoundBar>().Single();
            void Click(string label) => bar.Children.OfType<Button>().Single(b => Equals(b.Content, label))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("上一轮");
            Check(viewer.AtRound == 2, "previous round");
            AddRound(4);
            seq = Sequence();
            AwaitView(viewer, () => viewer.Seen == seq);
            Check(viewer.AtRound == 2 && !viewer.Revealed, "live update respects manual rewind");
            Click("显示全部");
            Check(viewer.AtRound == 4, "return to live");
            AddRound(5);
            seq = Sequence();
            AwaitView(viewer, () => viewer.Seen == seq && viewer.AtRound == 5);
        }
        finally
        {
            viewer.Close();
            link.Publish(game, true);
        }
    }

    static void AwaitView(PublicWatch viewer,Func<bool> ready)
    {
        if(ready())return;
        var frame=new DispatcherFrame();
        var limit=new DispatcherTimer {Interval=TimeSpan.FromSeconds(5)};
        limit.Tick+=(_,_)=>frame.Continue=false;
        void Changed() {if(ready())frame.Continue=false;}
        viewer.Updated+=Changed;
        try {limit.Start();Dispatcher.PushFrame(frame);}
        finally {viewer.Updated-=Changed;limit.Stop();}
        Check(ready(),"live viewer event");
    }

    static void CheckEngine(string home, string generation, CardMatch plan)
    {
        var root = Path.Combine(home, ".local", "Matches");
        string openId = Guid.NewGuid().ToString("N");
        var observed = new HashSet<int>();
        int decisions = 0;
        Task<JsonElement> Answer(int seat, string action, object data, CancellationToken stop)
        {
            object reply = action switch
            {
                "seal" => new { number = 55 },
                "guess" => new { kind = "ge" },
                "turn" => new { kind = "pass" },
                "note" => new { text = "offline" },
                "review" => new { ok = true },
                _ => throw new InvalidDataException()
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(reply));
        }
        var unshared = MatchHost.RunMatch(plan.Config, plan.Hash, root, null, default, customAsk: Answer)
            .GetAwaiter().GetResult();
        Check(unshared.Error == null && !File.Exists(PublicProgress.EventPath(home, generation, unshared.MatchId)),
            "a common ledger never implies export for a league fixture");
        var received=new ConcurrentQueue<(string Kind,PublicProgress Info)>();
        using var ready=new ManualResetEventSlim();
        using var complete=new ManualResetEventSlim();
        using var interruptedEvent=new ManualResetEventSlim();
        string brokenId=Guid.NewGuid().ToString("N");
        ProgressSubscription Listen(string id) => new(ProgressSubscription.Match(generation,id),line=>{
            if(line==ProgressSubscription.Ready || line==ProgressSubscription.Lost)return;
            var info=PublicProgress.ParseSignal(line,generation,id,out var kind);
            received.Enqueue((kind,info));
            if(kind=="MatchStarted")ready.Set();
            if(kind=="MatchCompleted")complete.Set();
            if(kind=="MatchInterrupted")interruptedEvent.Set();
        });
        ProgressSubscription? live=null;
        var shared = MatchHost.RunMatch(plan.Config, plan.Hash, root, null, default, customAsk: (seat, action, data, token) =>
        {
            live??=Listen(openId);
            Check(ready.Wait(4000),"pipe started");
            var item = PublicReplay.Read(home, generation, openId)!;
            observed.Add(item.Info.Stage);
            if (item.Info.Terminal || item.Ending.Length != 0 || item.Story.OfType<DecisionItem>().Any(x=>x.Choice!=null))
                throw new InvalidDataException("unrevealed result");
            if (action == "turn") ++decisions;
            return Answer(seat, action, data, token);
        }, explicitMatchId: openId, spectatorHome: home).GetAwaiter().GetResult();
        using (live) Check(complete.Wait(4000),"terminal signal before disconnect "+shared.Error+" ("+decisions+"): "+
            string.Join(",",received.Select(i=>i.Kind)));
        var messages=received.ToArray();
        Check(messages.Select(m=>m.Kind).ToHashSet().SetEquals(["MatchStarted","RoundCompleted","GuessStarted",
            "OvertimeStarted","ResultDecided","MatchCompleted"]) &&
            messages.Select(m=>(m.Kind,m.Info.Sequence)).Distinct().Count()==messages.Length &&
            messages.Where(m=>m.Kind=="OvertimeStarted").Select(m=>m.Info.Stage).SequenceEqual([1,2]) &&
            messages.Count(m=>m.Kind=="GuessStarted")==4 &&
            messages.Count(m=>m.Kind=="RoundCompleted")==3 &&
            messages.Count(m=>m.Kind=="ResultDecided")==1 &&
            messages.Last().Kind=="MatchCompleted","all milestones and no duplicate rounds");
        string signal=messages[0].Info.Signal(generation,"MatchStarted");
        Reject(()=>PublicProgress.ParseSignal(signal+"|private",generation,openId,out _),"extra pipe fields");
        Reject(()=>PublicProgress.ParseSignal(signal,generation,brokenId,out _),"mismatched match");
        var final = PublicReplay.Read(home,generation,openId)!;
        Check(shared.Error == null && decisions == 8 && observed.SetEquals([0,1,2]) && final.Info.State == "done"
            && final.Ending.OfType<ResultItem>().Single() is {Left.Points:-0.5m,Right.Points:-0.5m}
            && final.Explanation!.Contains("各扣"), "actual saves, both overtimes and double final pass");
        ready.Reset();
        var stopped = MatchHost.RunMatch(plan.Config, plan.Hash, root, null, default,
            customAsk: (_, _, _, _) => {
                live=Listen(brokenId);
                Check(ready.Wait(4000),"interrupted match welcome");
                throw new InvalidOperationException("private diagnostic");
            }, explicitMatchId:brokenId,spectatorHome: home).GetAwaiter().GetResult();
        using(live)Check(interruptedEvent.Wait(4000),"interruption delivered");
        var interrupted = PublicReplay.Read(home,generation,stopped.MatchId)!;
        Check(stopped.Error != null && interrupted.Info.State == "stopped" && interrupted.Story.Length == 0 &&
            interrupted.Ending.Length == 0, "interruption contains no pending seat or error");
    }
}
