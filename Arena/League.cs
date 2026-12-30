using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

internal sealed record LeagueRoster(Seat[] Seats, bool RequireThreeMirrors = false);
internal sealed record LeagueFixture(string FixtureId, int ScheduleRound, int Slot, Seat[] Seats, bool IsFamilyMirror, bool IsModelMirror);
internal sealed record LeagueRound(int ScheduleRound, LeagueFixture[] Fixtures);
internal sealed record LeagueSchedule(string Protocol, Seat[] Seats, LeagueRound[] Rounds, int TotalRounds, int TotalMatches, int FamilyMirrorMatches, int ModelMirrorMatches);

internal static class League
{
    public const string ScheduleProtocol = "arena.league.schedule.v1";
    public const int FixedPlayerCount = 6;
    public const int RoundCount = 5;
    public const int MatchesPerRound = 3;
    public const int TotalMatchCount = 15;
    private const long MaxConfigBytes = 65536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void ValidateRoster(Seat[] seats, bool requireThreeMirrors = false)
    {
        ArgumentNullException.ThrowIfNull(seats);
        if (seats.Length != FixedPlayerCount)
            throw new ArgumentException("Need exactly 6 seats.", nameof(seats));

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seat in seats)
        {
            if (seat == null)
                throw new ArgumentException("Null seat.", nameof(seats));
            ValidateField(seat.Id, nameof(seat.Id));
            ValidateField(seat.Name, nameof(seat.Name));
            ValidateField(seat.Family, nameof(seat.Family));
            ValidateField(seat.Model, nameof(seat.Model));
            if (!seenIds.Add(seat.Id))
                throw new ArgumentException("Seat IDs must be distinct.", nameof(seats));
        }

        if (requireThreeMirrors)
        {
            var groups = seats.GroupBy(s => s.Family, StringComparer.Ordinal).ToArray();
            if (groups.Length != 3 || groups.Any(g => g.Count() != 2))
                throw new ArgumentException("Three mirror pairs require exactly 3 families with 2 seats each.", nameof(seats));
            foreach (var g in groups)
            {
                var pair = g.ToArray();
                if (!string.Equals(pair[0].Model, pair[1].Model, StringComparison.Ordinal))
                    throw new ArgumentException("Mirror pair seats must share the same model.", nameof(seats));
            }
        }
    }

    public static LeagueSchedule Generate(Seat[] seats, bool requireThreeMirrors = false)
    {
        ValidateRoster(seats, requireThreeMirrors);
        var roster = (Seat[])seats.Clone();
        var rounds = new LeagueRound[RoundCount];
        int familyMirrors = 0;
        int modelMirrors = 0;

        for (int r = 0; r < RoundCount; r++)
        {
            int Ring(int k) => 1 + ((k + r) % 5);
            var pairs = new (int A, int B)[]
            {
                r % 2 == 0 ? (0, Ring(0)) : (Ring(0), 0),
                (Ring(1), Ring(4)),
                (Ring(2), Ring(3))
            };

            var fixtures = new LeagueFixture[MatchesPerRound];
            for (int s = 0; s < MatchesPerRound; s++)
            {
                var a = roster[pairs[s].A];
                var b = roster[pairs[s].B];
                bool sameFamily = string.Equals(a.Family, b.Family, StringComparison.Ordinal);
                bool sameModel = sameFamily && string.Equals(a.Model, b.Model, StringComparison.Ordinal);
                if (sameFamily) familyMirrors++;
                if (sameModel) modelMirrors++;
                fixtures[s] = new LeagueFixture($"R{r + 1}-M{s + 1}", r + 1, s + 1, [a, b], sameFamily, sameModel);
            }
            rounds[r] = new LeagueRound(r + 1, fixtures);
        }

        var schedule = new LeagueSchedule(ScheduleProtocol, roster, rounds, RoundCount, TotalMatchCount, familyMirrors, modelMirrors);
        Validate(schedule);
        return schedule;
    }

    public static void Validate(LeagueSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (!string.Equals(schedule.Protocol, ScheduleProtocol, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected schedule protocol.");
        try { ValidateRoster(schedule.Seats, false); }
        catch (ArgumentException ex) { throw new InvalidOperationException(ex.Message, ex); }
        if (schedule.TotalRounds != RoundCount)
            throw new InvalidOperationException("Invalid total rounds.");
        if (schedule.TotalMatches != TotalMatchCount)
            throw new InvalidOperationException("Invalid total matches.");
        if (schedule.Rounds == null || schedule.Rounds.Length != RoundCount)
            throw new InvalidOperationException("Expected exactly 5 rounds.");

        var rosterById = schedule.Seats.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var seenPairs = new HashSet<(string, string)>();
        var seenFixtureIds = new HashSet<string>(StringComparer.Ordinal);
        int familyMirrors = 0;
        int modelMirrors = 0;

        for (int r = 0; r < RoundCount; r++)
        {
            var round = schedule.Rounds[r] ?? throw new InvalidOperationException("Null round.");
            if (round.ScheduleRound != r + 1)
                throw new InvalidOperationException("Round numbering mismatch.");
            if (round.Fixtures == null || round.Fixtures.Length != MatchesPerRound)
                throw new InvalidOperationException("Expected exactly 3 fixtures per round.");

            var seenInRound = new HashSet<string>(StringComparer.Ordinal);
            for (int s = 0; s < MatchesPerRound; s++)
            {
                var f = round.Fixtures[s] ?? throw new InvalidOperationException("Null fixture.");
                string expectedId = $"R{r + 1}-M{s + 1}";
                if (f.ScheduleRound != r + 1 || f.Slot != s + 1 || !string.Equals(f.FixtureId, expectedId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Fixture identity mismatch.");
                if (!seenFixtureIds.Add(f.FixtureId))
                    throw new InvalidOperationException("Duplicate fixture ID.");
                if (f.Seats == null || f.Seats.Length != 2 || f.Seats[0] == null || f.Seats[1] == null)
                    throw new InvalidOperationException("Fixture must have 2 seats.");

                var a = f.Seats[0];
                var b = f.Seats[1];
                if (!rosterById.TryGetValue(a.Id, out var ra) || !Equals(ra, a))
                    throw new InvalidOperationException("Seat 0 does not match roster.");
                if (!rosterById.TryGetValue(b.Id, out var rb) || !Equals(rb, b))
                    throw new InvalidOperationException("Seat 1 does not match roster.");
                if (string.Equals(a.Id, b.Id, StringComparison.Ordinal))
                    throw new InvalidOperationException("Self-match is not allowed.");
                if (!seenInRound.Add(a.Id) || !seenInRound.Add(b.Id))
                    throw new InvalidOperationException("Duplicate seat within the same round.");

                var pair = StringComparer.Ordinal.Compare(a.Id, b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id);
                if (!seenPairs.Add(pair))
                    throw new InvalidOperationException("Duplicate unordered pairing across schedule.");

                bool sameFamily = string.Equals(a.Family, b.Family, StringComparison.Ordinal);
                bool sameModel = sameFamily && string.Equals(a.Model, b.Model, StringComparison.Ordinal);
                if (f.IsFamilyMirror != sameFamily || f.IsModelMirror != sameModel)
                    throw new InvalidOperationException("Mirror flag mismatch.");
                if (sameFamily) familyMirrors++;
                if (sameModel) modelMirrors++;
            }

            if (seenInRound.Count != FixedPlayerCount)
                throw new InvalidOperationException("Round must include all 6 players once.");
        }

        if (seenPairs.Count != TotalMatchCount)
            throw new InvalidOperationException("Expected 15 distinct unordered pairings.");
        if (familyMirrors != schedule.FamilyMirrorMatches || modelMirrors != schedule.ModelMirrorMatches)
            throw new InvalidOperationException("Mirror match count mismatch.");
    }

    public static LeagueSchedule ScheduleFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Config path required.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[MaxConfigBytes + 1];
        int total = 0;
        while (total < buf.Length)
        {
            int read = stream.Read(buf, total, buf.Length - total);
            if (read == 0) break;
            total += read;
        }
        if (total > MaxConfigBytes)
            throw new InvalidDataException("Config file exceeds size limit.");

        var text = StrictUtf8.GetString(buf, 0, total).TrimStart('\uFEFF');
        var roster = JsonSerializer.Deserialize<LeagueRoster>(text, MatchHost.Json);
        if (roster?.Seats == null)
            throw new InvalidDataException("Roster seats required.");
        return Generate(roster.Seats, roster.RequireThreeMirrors);
    }

    private static void ValidateField(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value != value.Trim() ||
            value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw new ArgumentException($"Invalid seat {fieldName}.", "seats");
    }
}
