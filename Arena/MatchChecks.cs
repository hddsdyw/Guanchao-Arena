using System;

namespace Guanchao.Arena;

internal static class MatchChecks
{
    private static void A(bool ok, string msg)
    {
        if (!ok) throw new InvalidOperationException(msg);
    }

    private static void Throws(Action a, string m)
    {
        bool threw = false;
        try { a(); } catch { threw = true; }
        A(threw, m);
    }

    private static Match New(int starter = 0)
    {
        var seats = new[] { new Seat("a", "A", "cat", "x"), new Seat("b", "B", "dog", "y") };
        return new Match(seats, starter, new[] { "cat", "dog", "bird" });
    }

    private static void Pass(Match m)
    {
        m.Play(m.Next, new Move("pass"));
        m.Play(m.Next, new Move("pass"));
    }

    private static void Say(Match m)
    {
        m.Play(m.Next, new Move("say", "a"));
        m.Play(m.Next, new Move("say", "b"));
    }

    public static void Run()
    {
        foreach (int start in new[] { 0, 1 })
        {
            var full = New(start);
            foreach (int n in new[] { 20, 5, 5 })
            {
                for (int i = 0; i < n; i++) Say(full);
                A(full.FinalOnly && full.Next == start, "final");
                Pass(full);
            }
            A(!full.Done && full.FinalOnly && full.Round == 30, "second chance");
            Pass(full);
            A(full.Done && full.Points.SequenceEqual(new[] { -5, -5 }) && full.Events.Count == 68, "final penalty");
            Throws(() => Pass(full), "closed");
            for (int passes = 0; passes <= 3; passes++)
                foreach (int x in new[] { 0, 1, 2 })
                    foreach (int y in new[] { 0, 1, 2 })
                    {
                        if (x + y == 0) continue;
                        var m = New(start);
                        for (int k = 0; k < passes; k++) Pass(m);
                        int stage = Math.Min(passes, 2), win = 10 + stage * 5;
                        A(m.Stage == stage && m.Round == stage + 1 && m.FinalOnly == (passes == 3), "early stage");
                        Move Pick(int i) => i == 0 ? new("pass") : new("guess", i == 1 ? "bird" : m.Next == 0 ? "dog" : "cat");
                        m.Play(start, Pick(x));
                        Throws(() => m.Play(m.Next, new Move("say", "x")), "sealed");
                        m.Play(1 - start, Pick(y));
                        int score(int a, int b) => a == 2 ? win : a == 0 && b == 1 ? (stage == 0 ? 10 : 2) : 0;
                        A(m.Done && m.Points[start] == score(x, y) &&
                          m.Points[1 - start] == score(y, x) - (x == 2 && y == 2 ? 5 : 0), "payoff");
                    }
        }
        var u = New();
        Throws(() => u.Play(1, new("pass")), "turn");
        Throws(() => u.Play(0, new("guess", "unknown")), "pool");
        u.Play(0, new("say", string.Concat(Enumerable.Repeat("🌊", 301))));
        A(u.Events.Single().Text.Length == 600 && u.Events[0].Length == 301, "unicode");
        u.Play(1, new("say", new string('x', 259) + "。" + new string('x', 50)));
        A(u.Events[1].Text.Length == 260, "sentence");
    }
}
