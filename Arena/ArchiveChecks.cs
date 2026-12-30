namespace Guanchao.Arena;

internal static class ArchiveChecks
{
    public static void Run()
    {
        var g = new Game("test", [new("a", "Alice", "GPT", "x"), new("b", "Bob", "GPT", "x")], ["GPT"], "v1", "h")
        {
            Events = [new(1, 0, "guess", "GPT", 3), new(1, 1, "pass", "", 0)],
            Points = [10, 0],
            Notes = ["secret", null]
        };
        var c = new Correction("test", 2, [10, 0], [0, 10], "test");
        var scores = Archive.Totals([g, g], [c, c]);
        if (scores["a"] != 0 || scores["b"] != 10 || g.Points[0] != 10) throw new Exception("ledger");
        var frames = Archive.Replay(g, false);
        if (frames.Length != 3 || frames[0].Contains("GPT") || frames[1].Contains("弃权") ||
           !frames[2].Contains("Alice") || !Archive.Replay(g, true)[0].Contains("GPT")) throw new Exception("replay");
        try { Archive.Latest(g, [c with { Version = 3 }]); throw new Exception("gap"); }
        catch (InvalidOperationException) { }
    }
}
