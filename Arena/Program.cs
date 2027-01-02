using System.Security.Cryptography;
using System.Windows;

namespace Guanchao.Arena;

public partial class MainWindow : Window
{
    Opening round = NewRound();
    static Opening NewRound() => Opening.Seal(RandomNumberGenerator.GetInt32(101));

    public MainWindow()
    {
        InitializeComponent();
        High.Click += (_, _) => Reveal(Guess.GreaterOrEqual);
        Low.Click += (_, _) => Reveal(Guess.LessOrEqual);
        RangeChoice.Click += (_, _) => Reveal(Guess.Range);
        Lower.ValueChanged += (_, _) => UpdateRange();
        Again.Click += (_, _) => { round = NewRound(); ResetView(); };
        ResetView();
    }

    void UpdateRange() => RangeChoice.Content = $"猜 {Lower.Value:0} ～ {Lower.Value + 44:0}";

    void ResetView()
    {
        UpdateRange();
        Choices.IsEnabled = true;
        Again.IsEnabled = false;
        Result.Text = "双方数字已锁定。点击任一猜测按钮即可揭晓，每局只能猜一次。";
    }

    void Reveal(Guess choice)
    {
        if (!Choices.IsEnabled) return;
        var (a, x, hit) = round.Decide(choice, (int)Lower.Value);
        var label = choice == Guess.Range ? RangeChoice.Content :
            choice == Guess.GreaterOrEqual ? High.Content : Low.Content;
        Result.Text = $"{(hit ? "猜中了，你先手" : "没有猜中，A 先手")}　·　{label}\nA 的密封数为 {a}，一半为 {a / 2.0:0.#}，裁判抽出的 X 为 {x}。";
        Choices.IsEnabled = false;
        Again.IsEnabled = true;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--builtin-player", var packed]) return BuiltinPlayer.Run(packed).GetAwaiter().GetResult();
        if (args is ["--player-history", var selected])
        {
            try { return BuiltinPlayer.ShowHistory(selected); }
            catch (Exception) { return 2; }
        }
        if (args is ["--opening", var path])
            return PlayerProtocol.Run(path).GetAwaiter().GetResult();
        if (args is ["--watch-public", var generation, var matchId])
        {
            if (!ArenaProtocol.PublicProgress.Token(matchId) || !ArenaProtocol.PublicProgress.Token(generation)) return 2;
            return new Application().Run(new PublicWatch(PlayerCards.Home, generation, matchId));
        }
        if (args is ["--lineup", var saved])
        {
            if (!ArenaProtocol.PublicProgress.Token(saved)) return 2;
            return new Application().Run(new ArenaWindow(savedGeneration: saved));
        }
        if (args.Length > 0 && args is not ["--self-test"])
        {
            try
            {
                object output = args switch
                {
                    ["--match", var file] => MatchHost.Start(file, null, default).GetAwaiter().GetResult(),
                    ["--resume", var file, var id] => MatchHost.Start(file, null, default, id).GetAwaiter().GetResult(),
                    ["--resume", var file, var id, "--skip", var pending] => MatchHost.Start(file, null, default, id, pending).GetAwaiter().GetResult(),
                    ["--standings"] => MatchHost.Standings(),
                    ["--correct", var id, var ver, var x, var y, var why] => MatchHost.Correct(id, int.Parse(ver), int.Parse(x), int.Parse(y), why),
                    ["--replay", var file, var view, var filter] when view is "judge" or "public" => Archive.Replay(MatchHost.ReadReplay(file), view == "judge", filter),
                    ["--schedule", var file] => League.ScheduleFromFile(file),
                    ["--league", var file] => LeagueRunner.RunFromFile(file, default).GetAwaiter().GetResult(),
                    _ => throw new ArgumentException()
                };
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(output, MatchHost.Json));
                return output is Game { Error: not null } or LeagueRunResult { HasErrors: true } ? 1 : 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return 2; }
        }
        if (args is ["--self-test"])
        {
            try
            {
                Opening.Check();
                PlayerChecks.Run();
                AudienceChecks.Run();
                MatchChecks.Run(); ArchiveChecks.Run();
                LeagueChecks.Run();
                LeagueRunChecks.Run();
                new ArenaWindow().CheckReplay();
                new LeagueWindow().CheckSixSeatPanel();
                var window = new MainWindow();
                window.Reveal(Guess.Range);
                window.Measure(new Size(680, 600));
                return window.Again.IsEnabled && !window.Choices.IsEnabled ? 0 : 1;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        return new Application().Run(new ArenaWindow());
    }
}
