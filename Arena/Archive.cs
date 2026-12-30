using System.Text.Json;
using System.IO;
using System.Linq;
using System.Collections.Generic;
namespace Guanchao.Arena;

internal sealed record Correction(string MatchId, int Version, int[] Old, int[] Revised, string Reason);

internal static class Archive
{
    public static Dictionary<string, int> Totals(IEnumerable<Game> games, IEnumerable<Correction> corrections)
    {
        var corr = corrections.ToList();
        var seatMap = new Dictionary<string, (string Family, string Model)>();
        var locked = new Dictionary<string, Game>();
        foreach (var g in games)
        {
            if (g.Seats is null || g.Seats.Length != 2) throw new InvalidOperationException("seats " + g.MatchId);
            if (g.Seats[0].Id == g.Seats[1].Id) throw new InvalidOperationException("dup seat id " + g.MatchId);
            foreach (var s in g.Seats)
            {
                var sig = (s.Family, s.Model);
                if (seatMap.TryGetValue(s.Id, out var seen))
                {
                    if (seen != sig) throw new InvalidOperationException("seat mismatch " + s.Id);
                }
                else seatMap[s.Id] = sig;
            }
            if (g.Points is null) continue;
            if (g.Points.Length != 2) throw new InvalidOperationException("points " + g.MatchId);
            if (!locked.TryGetValue(g.MatchId, out var e)) { locked[g.MatchId] = g; continue; }
            if (!SameSeats(e.Seats, g.Seats)) throw new InvalidOperationException("seat conflict " + g.MatchId);
            if (!e.Points!.SequenceEqual(g.Points)) throw new InvalidOperationException("result conflict " + g.MatchId);
        }
        var totals = new Dictionary<string, int>();
        foreach (var g in locked.Values)
        {
            var v = Latest(g, corr);
            checked
            {
                for (int i = 0; i < 2; i++) { var id = g.Seats[i].Id; totals[id] = totals.GetValueOrDefault(id) + v[i]; }

            }
        }
        return totals;
    }

    static bool SameSeats(Seat[] a, Seat[] b) => a.Length == b.Length && a.Zip(b, (x, y) => x.Id == y.Id && x.Family == y.Family && x.Model == y.Model).All(t => t);

    public static int[] Latest(Game g, IEnumerable<Correction> changes)
    {
        if (g.Points is null) throw new InvalidOperationException("no points " + g.MatchId);
        if (g.Points.Length != 2) throw new InvalidOperationException("shape " + g.MatchId);
        var cur = (int[])g.Points.Clone();
        var groups = changes.Where(c => c.MatchId == g.MatchId).GroupBy(c => c.Version)
            .Select(x => x.ToList()).OrderBy(x => x[0].Version).ToList();
        int expect = 2;
        foreach (var grp in groups)
        {
            var first = grp[0];
            if (first.Version != expect) throw new InvalidOperationException("version gap " + g.MatchId + " " + first.Version);
            foreach (var c in grp.Skip(1))
                if (!Same(c, first)) throw new InvalidOperationException("conflicting version " + g.MatchId + " " + first.Version);
            if (first.Reason is null || first.Reason.Trim().Length == 0) throw new InvalidOperationException("reason " + g.MatchId);
            if (first.Old is null || first.Old.Length != 2 || first.Revised is null || first.Revised.Length != 2)
                throw new InvalidOperationException("shape " + g.MatchId);
            if (!first.Old.SequenceEqual(cur)) throw new InvalidOperationException("old mismatch " + g.MatchId + " v" + first.Version);
            cur = (int[])first.Revised.Clone();
            expect++;
        }
        return cur;
    }

    static bool Same(Correction a, Correction b) =>
        (a.Old ?? Array.Empty<int>()).SequenceEqual(b.Old ?? Array.Empty<int>())
        && (a.Revised ?? Array.Empty<int>()).SequenceEqual(b.Revised ?? Array.Empty<int>())
        && a.Reason == b.Reason;

    // Text remains the public CLI / export format. The desktop uses typed items, never parses
    // player-supplied text for control markers, and never receives a live Game reference.
    public static string[] Replay(Game game, bool judge, string filter = "all") =>
        Timeline(game, judge, filter).Select(item => item.Text).ToArray();

    public static MatchItem[] Timeline(Game game, bool judge, string filter = "all")
    {
        if (filter is not ("all" or "guess" or "overtime" or "error" or "score")) throw new ArgumentException();
        var items = new List<MatchItem>();
        string Label(int seat) => judge ? game.Seats[seat].Name : "甲乙"[seat].ToString();
        int stage = 0, round = 0;
        void Add(MatchItem item, string tag = "say")
        {
            if (filter == "all" || filter == tag || (filter == "overtime" && stage > 0))
                items.Add(item);
        }

        if (game.Opening is { } o)
        {
            int a = o.GetProperty("a").GetInt32(), first = o.GetProperty("starter").GetInt32();
            int number = o.GetProperty("number").GetInt32(), x = o.GetProperty("x").GetInt32();
            var d = o.GetProperty("decision");
            var choice = d.GetProperty("kind").GetString() switch
            {
                "ge" => $"抽数 ≥ {number / 2m:0.#}",
                "le" => $"抽数 ≤ {number / 2m:0.#}",
                "range" => $"报数在 {d.GetProperty("lower").GetInt32()}～{d.GetProperty("lower").GetInt32() + 44}",
                _ => throw new InvalidDataException()
            };
            Add(new MatchItem(0, $"先手争夺  ·  {Label(a)} 报 {number}，抽到 {x}  ·  {Label(1 - a)} 猜{choice}，{(first == a ? "未猜中" : "猜中")}  ·  {Label(first)} 先手"));
        }

        var decisions = new List<Entry>();
        foreach (var e in game.Events)
        {
            round = e.Round;
            var speaker = Label(e.Seat);
            if (e.Kind == "say")
            {
                Add(new MessageItem(round, e.Seat, speaker, e.Text));
                continue;
            }
            if (e.Kind is not ("guess" or "pass")) throw new InvalidDataException();
            decisions.Add(e);
            // Even pass vs. guess stays secret until the other player has decided.
            Add(new DecisionItem(round, e.Seat, speaker, judge ? Pick(e) : null), "guess");
            if (decisions.Count % 2 == 0 && decisions[^2].Kind == "pass" && e.Kind == "pass")
            {
                stage++;
                if (stage <= 3)
                {
                    var next = stage == 3 ? "最终再次判定" : $"进入第 {stage} 次加赛";
                    Add(new MatchItem(round, $"双方弃权  ·  {next}"), filter == "guess" ? "guess" : "overtime");
                }
            }
        }
        if (game.Points is { } points)
        {
            SeatResult Result(int seat)
            {
                var s = game.Seats[seat];
                var e = decisions.TakeLast(2).FirstOrDefault(x => x.Seat == seat);
                bool? correct = e?.Kind == "guess" ? e.Text == game.Seats[1 - seat].Family : null;
                string verdict = e == null ? "无猜测记录" : Pick(e) +
                    (correct is null ? "" : correct.Value ? " · 猜中" : " · 未猜中");
                return new(s.Name, s.Family, s.Model, verdict, points[seat] / 10m, correct);
            }
            var a = Result(0);
            var b = Result(1);
            Add(new ResultItem(round, a, b), filter == "guess" ? "guess" : "score");
            if (game.Notes is [string left, string right])
                Add(new NotesItem(round, left, right));
        }
        if (game.Error != null || game.Pending != null)
            Add(new MatchItem(round, game.Error == "Cancelled" ? "比赛已取消 · 存档已保留" : $"裁判待办 · 阶段 {game.Stage}"), "error");
        if (game.Skipped.Count > 0) Add(new MatchItem(round, $"已跳过 {game.Skipped.Count} 项未决赛后操作"), "error");
        return items.ToArray();
    }

    static string Pick(Entry decision) => decision.Kind == "pass" ? "弃权" : "猜 " + decision.Text;
}

internal record MatchItem(int Round, string Description)
{
    public string Text => Description.Replace('\n', ' ').Replace('\r', ' ');
}
internal sealed record MessageItem(int Number, int Seat, string Speaker, string Body)
    : MatchItem(Number, $"第 {Number} 轮 · {Speaker}　{Body}");
internal sealed record DecisionItem(int Number, int Seat, string Speaker, string? Choice)
    : MatchItem(Number, $"第 {Number} 轮 · {Speaker} {Choice ?? "已决定"}");
internal sealed record SeatResult(string Name, string Family, string Model, string Choice, decimal Points, bool? Correct)
{
    public string Summary => $"{Name}（{Family} / {Model}）{Choice} · {Points:0.#} 分";
}
internal sealed record ResultItem(int Number, SeatResult Left, SeatResult Right)
    : MatchItem(Number, $"第 {Number} 轮 · 揭晓 · 本场得分　甲 {Left.Summary}　乙 {Right.Summary}");
internal sealed record NotesItem(int Number, string Left, string Right)
    : MatchItem(Number, $"留言 · 甲 {Left}   乙 {Right}");

// The opening is a prologue. All decisions and both notes belong to the dialogue round that produced them.
internal sealed class RoundCursor
{
    private MatchItem[] _items = [];
    private int[] _rounds = [];
    private int _index;
    public bool HasPrevious => _index > 0;
    public bool HasNext => _index + 1 < _rounds.Length;
    public bool HasItems => _items.Length > 0;
    public int Round => _rounds.Length == 0 ? 0 : _rounds[_index];
    public string Position => !HasItems ? "无匹配记录" : Round == 0 ? "开局" : $"第 {Round} 轮";
    public string ToggleLabel => HasNext ? "显示全部" : "回到开局";
    public MatchItem[] Visible => _items.TakeWhile(x => x.Round <= Round).ToArray();
    public string Text => string.Join(Environment.NewLine, Visible.Select(x => x.Text));

    public void Load(MatchItem[] items)
    {
        _items = items;
        _rounds = items.Select(x => x.Round).Prepend(0).Distinct().ToArray();
        _index = 0;
    }

    public void Seek(int round) => _index = Math.Max(0, Array.FindLastIndex(_rounds, x => x <= round));
    public void Step(int delta) => _index = Math.Clamp(_index + delta, 0, Math.Max(0, _rounds.Length - 1));
    public void Toggle() => _index = HasNext ? _rounds.Length - 1 : 0;
}
