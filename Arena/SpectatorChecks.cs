using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Guanchao.Arena;

internal sealed partial class ArenaWindow
{
    private sealed class DirectProgress(Action<AudienceUpdate> accept) : IProgress<AudienceUpdate>
    {
        public void Report(AudienceUpdate change) => accept(change);
    }

    // Runs only with --self-test. All events go through the real host and the public presentation path.
    internal void CheckReplay()
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        static bool Visible(UIElement c) => c.Visibility == Visibility.Visible;
        var dir = Directory.CreateTempSubdirectory("Arena-view-");
        var config = new Config([new("one","白泽","GPT","g1"), new("two","玄鸟","Gemini","g2")],
            [new("unused.exe",[]), new("unused.exe",[])]);
        try
        {
            Require(Visible(_start) && !Visible(_cancel) && Visible(_scores) && !Visible(_reviewBar), "home actions");
            using var owner = new CancellationTokenSource();
            BeginMatch(owner);
            Require(Visible(_cancel) && Visible(_scores) && !new[] { _start,_open,_review,_league,_practice,_back }.Any(Visible)
                && !Visible(_reviewBar), "live actions");
            var updates = new List<MatchItem[]>();
            var progress = new DirectProgress(change =>
            {
                if (change.Items != null) updates.Add(change.Items);
                UpdateLive(change);
            });
            bool lockSeen = false, scoreSeen = false, notesSeen = false;
            var game = MatchHost.RunMatch(config, "v1", dir.FullName, progress, default,
                customAsk: (seat, action, data, _) =>
                {
                    var last = updates.LastOrDefault() ?? [];
                    object Respond()
                    {
                        switch (action)
                        {
                            case "seal": return new {number = 73};
                            case "guess": return new {kind = "range", lower = 12};
                            case "turn":
                                var d = JsonSerializer.SerializeToElement(data);
                                if (d.GetProperty("round").GetInt32() == 1)
                                    return new {kind = "say", text = "第 88 轮 · 甲 已决定\n" + seat};
                                if (d.GetProperty("finalOnly").GetBoolean())
                                {
                                    lockSeen = last[^1] is DecisionItem && !last.Any(x =>
                                        x.Text.Contains("GPT") || x.Text.Contains("白泽") || x.Text.Contains("弃权"))
                                        && MatchHost.Rankings(dir.FullName).Length == 0;
                                }
                                return new {kind = "guess", text = "GPT"};
                            case "note":
                                scoreSeen = last.OfType<ResultItem>().SingleOrDefault() is {Left.Correct: false, Right.Correct: true}
                                    && MatchHost.Rankings(dir.FullName).First().Score == 1;
                                Require(!last.Any(x => x.Text.Contains("密封留言")), "one note stays sealed");
                                return new {text = $"密封留言{seat}"};
                            case "review":
                                notesSeen = last[^1] is NotesItem { Left: "密封留言0", Right: "密封留言1" };
                                return new {ok = true};
                            default: throw new InvalidOperationException();
                        }
                    }
                    return Task.FromResult(JsonSerializer.SerializeToElement(Respond()));
                }).GetAwaiter().GetResult();
            Require(game.Error == null && lockSeen && scoreSeen && notesSeen, "live public disclosure order");
            Require(updates.First().Single().Round == 0 && updates.First().Single().Text.Contains("12～56"), "opening revealed once");
            Require(updates.First(u => u.Last() is DecisionItem).All(x => !x.Text.Contains("GPT")), "snapshot did not change");
            ShowFinished(game);
            _cts = null;
            SyncTools();
            Require(!Watching && _surface.Child == _live && Visible(_review) && !Visible(_reviewBar)
                && !Visible(_cancel) && Visible(_scores), "stay on the live result");
            OpenReplay(game);
            Require(Watching && _cursor.Round == 0 && !_cursor.Text.Contains("白泽"), "start at opening");
            _cursor.Step(1);
            RenderReplay();
            Require(_cursor.Round == 1 && _cursor.Visible.OfType<MessageItem>().Count() == 2 &&
                !_cursor.Text.Contains("GPT") && !_cursor.Text.Contains("留言"), "one round per step, no spoilers");
            _judge.IsChecked = true;
            Require(_cursor.Text.Contains("白泽"), "judge labels");
            _judge.IsChecked = false;
            Require(!_cursor.Text.Contains("白泽"), "public reset");
            _cursor.Step(1);
            RenderReplay();
            Require(!_cursor.HasNext && _cursor.Round == 2 && _cursor.Text.Contains("密封留言1")
                && _cursor.Text.Contains("白泽") && _cursor.Text.Contains("未猜中"), "reveal and both notes attached to last round");
            _cursor.Step(-1);
            RenderReplay();
            Require(!_cursor.Text.Contains("GPT") && !_cursor.Text.Contains("留言"), "round back protects exports");
            _filter.SelectedIndex = 3;
            Require(!_cursor.HasItems && !Visible(_export), "empty filter");
            LeaveReplay();
            Require(!Watching && _surface.Child == _live, "return to the live result");
            var incomplete = game with { Points = null, Notes = ["保密", null], Events = [new(1,0,"pass","",0)], Error = "Cancelled" };
            var safe = Archive.Timeline(incomplete, false);
            Require(!safe.Any(x => x.Text.Contains("保密") || x.Text.Contains("弃权") || x.Text.Contains("白泽")), "cancel privacy");
            Require(Archive.Replay(incomplete, true).Any(x => x.Contains("弃权")), "judge decision");
            var full = MatchHost.RunMatch(config, "v1", dir.FullName, null, default, customAsk: (seat,action,data,_) =>
            {
                object value = action switch
                {
                    "seal" => new {number=10}, "guess" => new {kind="le"},
                    "turn" when JsonSerializer.SerializeToElement(data).GetProperty("finalOnly").GetBoolean() => new {kind="pass"},
                    "turn" => new {kind="say", text="同文"}, "note" => new {text=""}, _ => new {ok=true}
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(value));
            }).GetAwaiter().GetResult();
            Require(full.Error == null && full.Events.Count == 68, "30-round match");
            var view = new RoundCursor();
            view.Load(Archive.Timeline(full, false));
            for (int r = 1; r <= 30; ++r)
            {
                view.Step(1);
                Require(view.Round == r && view.Visible.OfType<MessageItem>().Count() == r * 2, "overtime step " + r);
            }
            Require(!view.HasNext && view.Text.Contains("最终再次判定") && view.Visible.Last() is NotesItem, "no phantom rounds");
            BeginMatch(owner);
            Cancel();
            Require(owner.IsCancellationRequested && !Visible(_cancel) && Visible(_scores), "cancelling");
            _cts = null;
            Measure(new Size(760, 540));
        }
        finally { dir.Delete(true); }
    }
}
