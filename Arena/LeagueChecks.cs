namespace Guanchao.Arena;

internal static class LeagueChecks
{
    private static void A(bool ok, string msg)
    {
        if (!ok) throw new InvalidOperationException(msg);
    }

    private static void Throws<T>(Action action, string msg) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(msg);
    }

    private static Seat[] StandardRoster() =>
    [
        new("gpt-a", "GPT-甲", "GPT", "gpt-demo"),
        new("gpt-b", "GPT-乙", "GPT", "gpt-demo"),
        new("gem-a", "Gemini-甲", "Gemini", "gem-demo"),
        new("gem-b", "Gemini-乙", "Gemini", "gem-demo"),
        new("cld-a", "Claude-甲", "Claude", "cld-demo"),
        new("cld-b", "Claude-乙", "Claude", "cld-demo")
    ];

    private static void AssertScheduleInvariants(LeagueSchedule schedule, Seat[] expectedRoster, int expectedFamilyMirrors, int expectedModelMirrors)
    {
        League.Validate(schedule);
        A(schedule.Protocol == League.ScheduleProtocol, "protocol");
        A(schedule.TotalRounds == 5, "total rounds");
        A(schedule.TotalMatches == 15, "total matches");
        A(schedule.FamilyMirrorMatches == expectedFamilyMirrors, "family mirror count");
        A(schedule.ModelMirrorMatches == expectedModelMirrors, "model mirror count");
        A(schedule.Rounds.Length == 5, "rounds length");

        var expectedIds = expectedRoster.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var seenPairs = new HashSet<(string, string)>();
        var firstSeatCount = expectedIds.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var familyMirrorPairs = new HashSet<(string, string)>();

        for (int r = 0; r < 5; r++)
        {
            var round = schedule.Rounds[r];
            A(round.ScheduleRound == r + 1 && round.Fixtures.Length == 3, "round shape");
            var seenInRound = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in round.Fixtures)
            {
                var id0 = f.Seats[0].Id;
                var id1 = f.Seats[1].Id;
                A(seenInRound.Add(id0) && seenInRound.Add(id1), "intra-round dup");
                firstSeatCount[id0]++;
                var pair = StringComparer.Ordinal.Compare(id0, id1) < 0 ? (id0, id1) : (id1, id0);
                A(seenPairs.Add(pair), "pair dup");
                if (f.IsFamilyMirror) familyMirrorPairs.Add(pair);
            }
            A(seenInRound.SetEquals(expectedIds), "round coverage");
        }

        A(seenPairs.Count == 15, "15 unordered pairs");
        A(firstSeatCount.Values.All(c => c is 2 or 3), "balanced first seat");
        A(familyMirrorPairs.Count == expectedFamilyMirrors, "mirror pair count");
    }

    public static void Run()
    {
        // 1. Standard 6-player 3x2 mirror roster
        var roster = StandardRoster();
        var s1 = League.Generate(roster, requireThreeMirrors: true);
        AssertScheduleInvariants(s1, roster, 3, 3);

        var mirrorIds = s1.Rounds.SelectMany(r => r.Fixtures)
            .Where(f => f.IsFamilyMirror)
            .Select(f =>
            {
                var a = f.Seats[0].Id;
                var b = f.Seats[1].Id;
                return StringComparer.Ordinal.Compare(a, b) < 0 ? (a, b) : (b, a);
            })
            .ToHashSet();
        var expectedMirrors = new HashSet<(string, string)>
        {
            ("gpt-a", "gpt-b"),
            ("gem-a", "gem-b"),
            ("cld-a", "cld-b")
        };
        A(mirrorIds.SetEquals(expectedMirrors), "exact 3 mirrors");

        // Determinism
        var s2 = League.Generate(StandardRoster(), requireThreeMirrors: true);
        var ids1 = s1.Rounds.SelectMany(r => r.Fixtures).Select(f => $"{f.FixtureId}:{f.Seats[0].Id}:{f.Seats[1].Id}").ToArray();
        var ids2 = s2.Rounds.SelectMany(r => r.Fixtures).Select(f => $"{f.FixtureId}:{f.Seats[0].Id}:{f.Seats[1].Id}").ToArray();
        A(ids1.SequenceEqual(ids2), "deterministic");

        // Defensive copy against caller mutation
        var mutable = StandardRoster();
        var snapshot = League.Generate(mutable, requireThreeMirrors: true);
        mutable[0] = new("tampered", "T", "X", "x");
        A(snapshot.Seats[0].Id == "gpt-a", "roster defensive copy");
        A(snapshot.Rounds[0].Fixtures[0].Seats[0].Id == "gpt-a", "fixture defensive copy");

        // 2. Permuted rosters
        Seat[] interleaved =
        [
            new("gpt-a", "GPT-甲", "GPT", "gpt-demo"),
            new("gem-a", "Gemini-甲", "Gemini", "gem-demo"),
            new("cld-a", "Claude-甲", "Claude", "cld-demo"),
            new("gpt-b", "GPT-乙", "GPT", "gpt-demo"),
            new("gem-b", "Gemini-乙", "Gemini", "gem-demo"),
            new("cld-b", "Claude-乙", "Claude", "cld-demo")
        ];
        AssertScheduleInvariants(League.Generate(interleaved, requireThreeMirrors: true), interleaved, 3, 3);
        var reversed = StandardRoster().Reverse().ToArray();
        AssertScheduleInvariants(League.Generate(reversed, requireThreeMirrors: true), reversed, 3, 3);

        // 3. Same-family different-model distinction
        Seat[] mixedModel =
        [
            new("gpt-a", "GPT-甲", "GPT", "gpt-model-1"),
            new("gpt-b", "GPT-乙", "GPT", "gpt-model-2"),
            new("gem-a", "Gemini-甲", "Gemini", "gem-demo"),
            new("gem-b", "Gemini-乙", "Gemini", "gem-demo"),
            new("cld-a", "Claude-甲", "Claude", "cld-demo"),
            new("cld-b", "Claude-乙", "Claude", "cld-demo")
        ];
        AssertScheduleInvariants(League.Generate(mixedModel, requireThreeMirrors: false), mixedModel, 3, 2);
        Throws<ArgumentException>(() => League.Generate(mixedModel, requireThreeMirrors: true), "reject diff model mirror");

        // 4. Negative & boundary validation
        Throws<ArgumentNullException>(() => League.Generate(null!), "null roster");
        Throws<ArgumentException>(() => League.Generate([]), "0 seats");
        Throws<ArgumentException>(() => League.Generate(StandardRoster().Take(2).ToArray()), "2 seats");
        Throws<ArgumentException>(() => League.Generate(StandardRoster().Take(5).ToArray()), "5 seats");
        Throws<ArgumentException>(() => League.Generate([.. StandardRoster(), new("extra", "Extra", "Qwen", "q")]), "7 seats");

        var withNull = StandardRoster();
        withNull[2] = null!;
        Throws<ArgumentException>(() => League.Generate(withNull), "null seat element");

        var dupId = StandardRoster();
        dupId[5] = dupId[0] with { Name = "Dup" };
        Throws<ArgumentException>(() => League.Generate(dupId), "dup seat id");

        foreach (var bad in new[] { "", "   ", " lead", "trail ", "a\nb", "a\0b", "a\tb", "a\u200Bb", "\uFEFFa", "a\u202Eb", new string('x', 101) })
        {
            var rId = StandardRoster(); rId[0] = rId[0] with { Id = bad };
            Throws<ArgumentException>(() => League.Generate(rId), "bad id");
            var rName = StandardRoster(); rName[0] = rName[0] with { Name = bad };
            Throws<ArgumentException>(() => League.Generate(rName), "bad name");
            var rFam = StandardRoster(); rFam[0] = rFam[0] with { Family = bad };
            Throws<ArgumentException>(() => League.Generate(rFam), "bad family");
            var rMod = StandardRoster(); rMod[0] = rMod[0] with { Model = bad };
            Throws<ArgumentException>(() => League.Generate(rMod), "bad model");
        }

        Seat[] sixDistinct =
        [
            new("s1", "S1", "GPT", "m1"),
            new("s2", "S2", "Gemini", "m2"),
            new("s3", "S3", "Claude", "m3"),
            new("s4", "S4", "DeepSeek", "m4"),
            new("s5", "S5", "Qwen", "m5"),
            new("s6", "S6", "Grok", "m6")
        ];
        AssertScheduleInvariants(League.Generate(sixDistinct, requireThreeMirrors: false), sixDistinct, 0, 0);
        Throws<ArgumentException>(() => League.Generate(sixDistinct, requireThreeMirrors: true), "reject 0 mirrors");

        Seat[] threePlusOnes =
        [
            new("s1", "S1", "GPT", "m1"),
            new("s2", "S2", "GPT", "m1"),
            new("s3", "S3", "GPT", "m1"),
            new("s4", "S4", "Gemini", "m2"),
            new("s5", "S5", "Claude", "m3"),
            new("s6", "S6", "Qwen", "m4")
        ];
        AssertScheduleInvariants(League.Generate(threePlusOnes, requireThreeMirrors: false), threePlusOnes, 3, 3);
        Throws<ArgumentException>(() => League.Generate(threePlusOnes, requireThreeMirrors: true), "reject 3+1+1+1");

        Seat[] fourPlusTwo =
        [
            new("s1", "S1", "GPT", "m1"),
            new("s2", "S2", "GPT", "m1"),
            new("s3", "S3", "GPT", "m1"),
            new("s4", "S4", "GPT", "m1"),
            new("s5", "S5", "Gemini", "m2"),
            new("s6", "S6", "Gemini", "m2")
        ];
        Throws<ArgumentException>(() => League.Generate(fourPlusTwo, requireThreeMirrors: true), "reject 4+2");

        // 5. Corrupted-schedule Validate negative tests
        var valid = League.Generate(StandardRoster(), requireThreeMirrors: true);

        Throws<InvalidOperationException>(() => League.Validate(valid with { Protocol = "bad" }), "bad protocol");
        Throws<InvalidOperationException>(() => League.Validate(valid with { Seats = null! }), "null schedule seats");
        var nullSeatRoster = StandardRoster();
        nullSeatRoster[0] = null!;
        Throws<InvalidOperationException>(() => League.Validate(valid with { Seats = nullSeatRoster }), "null seat in schedule");
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = valid.Rounds.Take(4).ToArray() }), "wrong round count");

        var shortRound = valid.Rounds.ToArray();
        shortRound[0] = shortRound[0] with { Fixtures = shortRound[0].Fixtures.Take(2).ToArray() };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = shortRound }), "wrong fixture count");

        var dupInRound = valid.Rounds.ToArray();
        var f0 = dupInRound[0].Fixtures.ToArray();
        var reusedSeat = f0[0].Seats[0];
        f0[1] = f0[1] with { Seats = [reusedSeat, f0[1].Seats[1]] };
        dupInRound[0] = dupInRound[0] with { Fixtures = f0 };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = dupInRound }), "dup in round");

        var selfMatch = valid.Rounds.ToArray();
        var fs = selfMatch[0].Fixtures.ToArray();
        fs[0] = fs[0] with { Seats = [fs[0].Seats[0], fs[0].Seats[0]] };
        selfMatch[0] = selfMatch[0] with { Fixtures = fs };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = selfMatch }), "self match");

        var dupPair = valid.Rounds.ToArray();
        var r0 = dupPair[0].Fixtures.ToArray();
        var r1 = dupPair[1].Fixtures.ToArray();
        var swapped = new[] { r0[0].Seats[1], r0[0].Seats[0] };
        // Replace fixture 0 of round 1 with reversed pair from round 0, and adjust rest so round 1 still has 6 distinct IDs
        var remaining = r1.SelectMany(x => x.Seats).Where(s => s.Id != swapped[0].Id && s.Id != swapped[1].Id).ToArray();
        r1[0] = r1[0] with { Seats = swapped, IsFamilyMirror = r0[0].IsFamilyMirror, IsModelMirror = r0[0].IsModelMirror };
        r1[1] = r1[1] with { Seats = [remaining[0], remaining[1]], IsFamilyMirror = remaining[0].Family == remaining[1].Family, IsModelMirror = remaining[0].Family == remaining[1].Family && remaining[0].Model == remaining[1].Model };
        r1[2] = r1[2] with { Seats = [remaining[2], remaining[3]], IsFamilyMirror = remaining[2].Family == remaining[3].Family, IsModelMirror = remaining[2].Family == remaining[3].Family && remaining[2].Model == remaining[3].Model };
        dupPair[1] = dupPair[1] with { Fixtures = r1 };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = dupPair }), "dup pair across rounds");

        var tamperedSeat = valid.Rounds.ToArray();
        var ft = tamperedSeat[0].Fixtures.ToArray();
        ft[0] = ft[0] with { Seats = [ft[0].Seats[0] with { Model = "wrong-model" }, ft[0].Seats[1]] };
        tamperedSeat[0] = tamperedSeat[0] with { Fixtures = ft };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = tamperedSeat }), "seat model tampered");

        var badMirror = valid.Rounds.ToArray();
        var fm = badMirror[0].Fixtures.ToArray();
        fm[0] = fm[0] with { IsModelMirror = !fm[0].IsModelMirror };
        badMirror[0] = badMirror[0] with { Fixtures = fm };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = badMirror }), "mirror flag mismatch");

        var badFixtureId = valid.Rounds.ToArray();
        var fi = badFixtureId[0].Fixtures.ToArray();
        fi[0] = fi[0] with { FixtureId = "R9-M9" };
        badFixtureId[0] = badFixtureId[0] with { Fixtures = fi };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = badFixtureId }), "fixture id mismatch");

        var badRoundNum = valid.Rounds.ToArray();
        badRoundNum[0] = badRoundNum[0] with { ScheduleRound = 9 };
        Throws<InvalidOperationException>(() => League.Validate(valid with { Rounds = badRoundNum }), "round num mismatch");
    }
}
