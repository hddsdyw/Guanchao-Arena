using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace Guanchao.Arena;

internal static class LeagueRunChecks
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

    private static Launch[] DummyLaunches() => Enumerable.Repeat(new Launch("unused.exe", []), 6).ToArray();

    private static JsonElement FastReply(int seat, string action, object data)
    {
        if (action == "seal") return JsonSerializer.SerializeToElement(new { number = 50 });
        if (action == "guess") return JsonSerializer.SerializeToElement(new { kind = "ge" });
        if (action == "turn")
        {
            var json = JsonSerializer.SerializeToElement(data);
            var families = json.GetProperty("families");
            return JsonSerializer.SerializeToElement(new { kind = "guess", text = families[0].GetString() });
        }
        if (action == "note") return JsonSerializer.SerializeToElement(new { text = "gg" });
        return JsonSerializer.SerializeToElement(new { ok = true });
    }

    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "guanchao-g402-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static LeagueRunConfig BaseConfig(
        int maxConcurrency = 2,
        int? poolConcurrency = null,
        int[]? rounds = null,
        Dictionary<string, int>? fixtureBudgets = null,
        Dictionary<string, int>? seatBudgets = null,
        Dictionary<string, int>? poolBudgets = null) =>
        new(StandardRoster(), DummyLaunches(), MaxConcurrency: maxConcurrency, PoolConcurrency: poolConcurrency,
            FixtureBudgets: fixtureBudgets, SeatBudgets: seatBudgets, PoolBudgets: poolBudgets, Rounds: rounds);

    public static void Run()
    {
        TestLocksAndConcurrentStandings().GetAwaiter().GetResult();
        TestSlotReleaseAndCancel().GetAwaiter().GetResult();
        TestTargetedPauseAndResume().GetAwaiter().GetResult();
        TestBudgetIsolationAndUncertain().GetAwaiter().GetResult();
        TestFullLeagueAndStandings().GetAwaiter().GetResult();
        TestReviewRegressions().GetAwaiter().GetResult();
        TestPreflightBudgetAndRosterChecks().GetAwaiter().GetResult();
        TestConfigValidation();
    }

    private static async Task TestLocksAndConcurrentStandings()
    {
        var root = NewTempRoot();
        try
        {
            var cfg = BaseConfig(maxConcurrency: 3, rounds: [1]);
            using var stopPolling = new CancellationTokenSource();
            var pollTask = Task.Run(() =>
            {
                while (!stopPolling.IsCancellationRequested)
                {
                    _ = MatchHost.Standings(root);
                    _ = MatchHost.Board(root);
                }
            });

            var result = await LeagueRunner.RunAsync(cfg, root: root, customAsk: async (fx, seat, action, data, ct) =>
            {
                await Task.Delay(5, ct);
                return FastReply(seat, action, data);
            });
            stopPolling.Cancel();
            await pollTask;

            A(!result.HasErrors && result.Fixtures.Length == 3, "3 concurrent matches completed");
            var first = result.Fixtures[0];
            var corr = MatchHost.Correct(first.MatchId, 1, 20, 0, "check", root);
            A(corr.Version == 2, "correction written");

            // Same matchId concurrent execution must fail fast with IOException.
            var sameId = Guid.NewGuid().ToString("N");
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pairCfg = new Config([StandardRoster()[0], StandardRoster()[1]], [new("unused.exe", []), new("unused.exe", [])]);
            var holder = MatchHost.RunMatch(pairCfg, "h1", root, null, default, explicitMatchId: sameId,
                customAsk: async (seat, action, data, ct) =>
                {
                    entered.TrySetResult(true);
                    await release.Task;
                    return FastReply(seat, action, data);
                });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool busyCaught = false;
            try
            {
                await MatchHost.RunMatch(pairCfg, "h1", root, null, default, explicitMatchId: sameId,
                    customAsk: (seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            }
            catch (MatchBusyException ex) { busyCaught = ex.MatchId == sameId; }
            release.TrySetResult(true);
            await holder;
            A(busyCaught, "same matchId must throw MatchBusyException");

            // Conflicting (Family, Model) for same Seat.Id under concurrent start must reject one.
            var conflictCfg = new Config(
                [StandardRoster()[0] with { Model = "tampered-model" }, StandardRoster()[2]],
                [new("unused.exe", []), new("unused.exe", [])]);
            var t1 = MatchHost.RunMatch(pairCfg, "h2", root, null, default,
                customAsk: (seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            var t2 = MatchHost.RunMatch(conflictCfg, "h3", root, null, default,
                customAsk: (seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            bool sawConflict = false;
            try { await Task.WhenAll(t1, t2); }
            catch (InvalidDataException) { sawConflict = true; }
            A(sawConflict, "conflicting seat binding must be rejected");
        }
        finally { Cleanup(root); }
    }

    private static async Task TestSlotReleaseAndCancel()
    {
        var root = NewTempRoot();
        try
        {
            var r1 = await LeagueRunner.RunAsync(BaseConfig(maxConcurrency: 1, rounds: [1]), root: root,
                customAsk: async (fx, seat, action, data, ct) =>
                {
                    await Task.Delay(2, ct);
                    return FastReply(seat, action, data);
                });
            A(!r1.HasErrors && r1.PeakActiveCalls == 1, "max concurrency 1 peak");

            var poolActive = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            int poolOverlap = 0;
            var seatsById = StandardRoster().ToDictionary(s => s.Id, StringComparer.Ordinal);
            var r2 = await LeagueRunner.RunAsync(BaseConfig(maxConcurrency: 2, poolConcurrency: 1, rounds: [1]), root: root,
                customAsk: async (fx, seat, action, data, ct) =>
                {
                    var fxObj = r1.Schedule.Rounds[0].Fixtures.Single(x => x.FixtureId == fx);
                    var pool = seatsById[fxObj.Seats[seat].Id].Family;
                    if (poolActive.AddOrUpdate(pool, 1, (_, v) => v + 1) > 1) Interlocked.Increment(ref poolOverlap);
                    await Task.Delay(5, ct);
                    poolActive.AddOrUpdate(pool, 0, (_, v) => v - 1);
                    return FastReply(seat, action, data);
                });
            A(!r2.HasErrors && r2.PeakActiveCalls <= 2 && poolOverlap == 0, "pool concurrency enforced");

            // Cancelling a queued waiter must release slot & refund budget reservation.
            var coord = new LeagueCoordinator(BaseConfig(maxConcurrency: 1, fixtureBudgets: new() { ["R1-M2"] = 1 }));
            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = coord.DispatchAsync("R1-M1", "gpt-a", async ct =>
            {
                firstStarted.TrySetResult(true);
                await firstRelease.Task;
                return JsonSerializer.SerializeToElement(new { ok = true });
            }, default);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancelWaiter = new CancellationTokenSource();
            var waiter = coord.DispatchAsync("R1-M2", "gem-a",
                ct => Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true })), cancelWaiter.Token);
            await Task.Delay(20);
            cancelWaiter.Cancel();
            bool cancelled = false;
            try { await waiter; } catch (OperationCanceledException) { cancelled = true; }
            firstRelease.TrySetResult(true);
            await first;
            var snap = coord.GetFixtureBudget("R1-M2");
            A(cancelled && snap.Used == 0 && snap.Uncertain == 0, "waiter cancel refunds budget");
            // Slot must still be usable afterwards.
            await coord.DispatchAsync("R1-M2", "gem-a",
                ct => Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true })), default);
            A(coord.GetFixtureBudget("R1-M2").Used == 1, "slot usable after cancel");
        }
        finally { Cleanup(root); }
    }

    private static async Task TestTargetedPauseAndResume()
    {
        var root = NewTempRoot();
        try
        {
            var cfg = BaseConfig(maxConcurrency: 2, rounds: [1]);
            var coord = new LeagueCoordinator(cfg);
            var m1FirstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var m1FirstRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int m1Calls = 0;
            int m2Done = 0, m3Done = 0;

            var runTask = LeagueRunner.RunAsync(cfg, coord, root, customAsk: async (fx, seat, action, data, ct) =>
            {
                if (fx == "R1-M1")
                {
                    int n = Interlocked.Increment(ref m1Calls);
                    if (n == 1)
                    {
                        m1FirstStarted.TrySetResult(true);
                        await m1FirstRelease.Task;
                    }
                }
                else
                {
                    await Task.Delay(5, ct);
                }
                var reply = FastReply(seat, action, data);
                if (action == "review" && seat == 1)
                {
                    if (fx == "R1-M2") Interlocked.Increment(ref m2Done);
                    if (fx == "R1-M3") Interlocked.Increment(ref m3Done);
                }
                return reply;
            });

            await m1FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            coord.PauseFixture("R1-M1");
            m1FirstRelease.TrySetResult(true);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while ((Volatile.Read(ref m2Done) == 0 || Volatile.Read(ref m3Done) == 0) && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            A(m2Done == 1 && m3Done == 1, "other matches finish while R1-M1 paused");
            A(Volatile.Read(ref m1Calls) == 1, "R1-M1 paused before 2nd call");

            coord.ResumeFixture("R1-M1");
            var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            A(!result.HasErrors && result.Fixtures.All(f => f.Error == null), "all resumed cleanly");

            // Pause while queued for slot must yield slot without dispatching.
            var yieldCfg = BaseConfig(maxConcurrency: 1, rounds: [1]);
            var yieldCoord = new LeagueCoordinator(yieldCfg);
            var holdStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pausedRan = 0;
            var tHold = yieldCoord.DispatchAsync("R1-M1", "gpt-a", async ct =>
            {
                holdStarted.TrySetResult(true);
                await holdRelease.Task;
                return JsonSerializer.SerializeToElement(new { ok = true });
            }, default);
            await holdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tQueued = yieldCoord.DispatchAsync("R1-M2", "gem-a", ct =>
            {
                Interlocked.Increment(ref pausedRan);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true }));
            }, default);
            await Task.Delay(20);
            yieldCoord.PauseFixture("R1-M2");
            holdRelease.TrySetResult(true);
            await tHold;
            await Task.Delay(30);
            A(Volatile.Read(ref pausedRan) == 0, "paused queued waiter yielded without dispatch");
            yieldCoord.ResumeFixture("R1-M2");
            await tQueued.WaitAsync(TimeSpan.FromSeconds(5));
            A(Volatile.Read(ref pausedRan) == 1, "resumed queued waiter ran once");

            // Cancel while paused.
            using var cts = new CancellationTokenSource();
            var cancelCfg = BaseConfig(maxConcurrency: 1, rounds: [1]);
            var cancelCoord = new LeagueCoordinator(cancelCfg);
            cancelCoord.PauseAll();
            var cancelTask = LeagueRunner.RunAsync(cancelCfg, cancelCoord, root, cts.Token,
                (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            await Task.Delay(20);
            cts.Cancel();
            var cancelledRes = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
            A(cancelledRes.HasErrors && cancelledRes.Fixtures.All(f => f.Error == "Cancelled"), "cancel while paused");
        }
        finally { Cleanup(root); }
    }

    private static async Task TestBudgetIsolationAndUncertain()
    {
        var root = NewTempRoot();
        var root2 = NewTempRoot();
        var root3 = NewTempRoot();
        try
        {
            // Fixture budget isolation
            var fxCfg = BaseConfig(maxConcurrency: 2, rounds: [1], fixtureBudgets: new() { ["R1-M1"] = 2 });
            var fxRes = await LeagueRunner.RunAsync(fxCfg, root: root,
                customAsk: (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            var m1 = fxRes.Fixtures.Single(f => f.FixtureId == "R1-M1");
            A(m1.Error == "BudgetExhausted" && m1.UsedCalls == 2, "R1-M1 stopped at fixture budget");
            A(fxRes.Fixtures.Where(f => f.FixtureId != "R1-M1").All(f => f.Error == null && f.Points != null), "others unaffected by fixture budget");

            // Pool budget isolation (R1-M1 is GPT vs GPT in standard Berger schedule)
            var poolCfg = BaseConfig(maxConcurrency: 2, rounds: [1], poolBudgets: new() { ["GPT"] = 1 });
            var poolRes = await LeagueRunner.RunAsync(poolCfg, root: root2,
                customAsk: (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            var pm1 = poolRes.Fixtures.Single(f => f.FixtureId == "R1-M1");
            A(pm1.Error == "BudgetExhausted" && poolRes.PoolBudgets["GPT"].Used == 1, "GPT pool budget enforced");
            A(poolRes.Fixtures.Where(f => f.FixtureId != "R1-M1").All(f => f.Error == null), "other pools unaffected");

            // Uncertain call accounting
            var uncCfg = BaseConfig(maxConcurrency: 2, rounds: [1], fixtureBudgets: new() { ["R1-M1"] = 1 });
            var uncRes = await LeagueRunner.RunAsync(uncCfg, root: root3,
                customAsk: (fx, seat, action, data, ct) =>
                {
                    if (fx == "R1-M1") throw new TimeoutException("simulated");
                    return Task.FromResult(FastReply(seat, action, data));
                });
            var um1 = uncRes.Fixtures.Single(f => f.FixtureId == "R1-M1");
            A(um1.UncertainCalls == 1 && um1.UsedCalls == 0, "uncertain call held against budget");
        }
        finally { Cleanup(root); Cleanup(root2); Cleanup(root3); }
    }

    private static async Task TestFullLeagueAndStandings()
    {
        var root = NewTempRoot();
        try
        {
            var cfg = BaseConfig(maxConcurrency: 2);
            var result = await LeagueRunner.RunAsync(cfg, root: root,
                customAsk: (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            A(!result.HasErrors && result.Fixtures.Length == 15, "15 matches completed");
            A(result.Schedule.FamilyMirrorMatches == 3 && result.Schedule.ModelMirrorMatches == 3, "3 mirrors");
            A(result.Fixtures.Select(f => f.ScheduleRound).Distinct().OrderBy(x => x).SequenceEqual([1, 2, 3, 4, 5]), "5 schedule rounds");
            A(result.Fixtures.All(f => f.DialogueRound >= 1 && f.Points != null), "dialogue rounds distinct");

            var expectedTotals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var fx in result.Fixtures)
            {
                var schedFx = result.Schedule.Rounds[fx.ScheduleRound - 1].Fixtures[fx.Slot - 1];
                expectedTotals[schedFx.Seats[0].Id] = expectedTotals.GetValueOrDefault(schedFx.Seats[0].Id) + fx.Points![0];
                expectedTotals[schedFx.Seats[1].Id] = expectedTotals.GetValueOrDefault(schedFx.Seats[1].Id) + fx.Points![1];
            }
            var standingsJson = JsonSerializer.SerializeToElement(MatchHost.Standings(root), MatchHost.Json).GetProperty("tenths");
            foreach (var (id, sum) in expectedTotals)
                A(standingsJson.GetProperty(id).GetInt32() == sum, $"standings mismatch for {id}");
        }
        finally { Cleanup(root); }
    }

    private static async Task TestReviewRegressions()
    {
        var root = NewTempRoot();
        var rootCancel = NewTempRoot();
        try
        {
            // R1: Paused queued waiter must NOT hold a budget reservation and cause false BudgetExhausted.
            var r1Cfg = new LeagueRunConfig(
                StandardRoster(),
                DummyLaunches(),
                MaxConcurrency: 3,
                PoolConcurrency: 1,
                PoolBudgets: new() { ["P"] = 2 },
                SeatPools: new()
                {
                    ["gpt-a"] = "P", ["gpt-b"] = "P", ["gem-a"] = "P",
                    ["gem-b"] = "P", ["cld-a"] = "P", ["cld-b"] = "P"
                });
            var r1Coord = new LeagueCoordinator(r1Cfg);
            var cStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tC = r1Coord.DispatchAsync("R1-M1", "gpt-a", async ct =>
            {
                cStarted.TrySetResult(true);
                await cRelease.Task;
                return JsonSerializer.SerializeToElement(new { ok = true });
            }, default);
            await cStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tA = r1Coord.DispatchAsync("R1-M2", "gem-a",
                ct => Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true })), default);
            await Task.Delay(20);
            r1Coord.PauseFixture("R1-M2");
            var tB = r1Coord.DispatchAsync("R1-M3", "cld-a",
                ct => Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true })), default);
            cRelease.TrySetResult(true);
            await Task.WhenAll(tC, tB).WaitAsync(TimeSpan.FromSeconds(5));
            A(r1Coord.PoolBudgetSnapshot()["P"].Used == 2, "R1 active matches consumed both budget slots");
            r1Coord.ResumeFixture("R1-M2");
            bool aExhausted = false;
            try { await tA.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (BudgetExhaustedException) { aExhausted = true; }
            A(aExhausted, "R1 paused waiter gets BudgetExhausted only after resuming");

            // R2: Cancelling during round 1 must not create match files for rounds 2..5.
            using var r2Cts = new CancellationTokenSource();
            var r2Res = await LeagueRunner.RunAsync(BaseConfig(maxConcurrency: 2), root: rootCancel, token: r2Cts.Token,
                customAsk: (fx, seat, action, data, ct) =>
                {
                    if (fx.StartsWith("R1-", StringComparison.Ordinal)) r2Cts.Cancel();
                    return Task.FromResult(FastReply(seat, action, data));
                });
            var matchFiles = Directory.EnumerateFiles(rootCancel, "*.json").Count();
            A(r2Res.HasErrors && r2Res.Fixtures.Length == 3 && matchFiles <= 3, "R2 cancelled run stops before rounds 2..5");

            // R3: MatchHost.Read uses FileShare.ReadWrite|Delete and ReadReplay serializes with ledger.lock on Windows.
            var r3Path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json");
            var validGame = new Game(Guid.NewGuid().ToString("N"), [StandardRoster()[0], StandardRoster()[1]], ["GPT"], "R01-R15.v1", "h");
            File.WriteAllBytes(r3Path, JsonSerializer.SerializeToUtf8Bytes(validGame, MatchHost.Json));
            using (var writer = new FileStream(r3Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                A(MatchHost.Read(r3Path).MatchId == validGame.MatchId, "R3 Read succeeds while another handle is open");
            }
            using (var stopR3 = new CancellationTokenSource())
            {
                var r3Writer = Task.Run(() =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        var tmp = r3Path + ".tmp";
                        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(validGame with { Stage = i % 3 }, MatchHost.Json));
                        try { File.Move(tmp, r3Path, true); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { try { File.Delete(tmp); } catch (IOException) { } }
                        Thread.Sleep(1);
                    }
                    stopR3.Cancel();
                });
                int reads = 0;
                while (!stopR3.IsCancellationRequested)
                {
                    _ = MatchHost.ReadReplay(r3Path);
                    reads++;
                }
                await r3Writer;
                A(reads >= 0, "R3 ReadReplay completed without sharing crash");
            }

            // R4: Corrupt unrelated JSON in root causes per-fixture error in LeagueRunner instead of throwing out of Task.WhenAll.
            var badPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllBytes(badPath, JsonSerializer.SerializeToUtf8Bytes(validGame, MatchHost.Json).ToArray());
            File.WriteAllText(badPath, JsonSerializer.Serialize(validGame, MatchHost.Json).Replace("R01-R15.v1", "bad-rule"));
            var r4Res = await LeagueRunner.RunAsync(BaseConfig(maxConcurrency: 2, rounds: [1]), root: root,
                customAsk: (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            A(r4Res.HasErrors && r4Res.Fixtures.Length == 3 && r4Res.Fixtures.All(f => f.Error == "InvalidDataException"), "R4 corrupt file isolated as fixture error");

            // R7: Null notes / out-of-range pending seat rejected with InvalidDataException.
            var nullNotesPath = Path.Combine(root, "null-notes.json");
            var nullNotesJson = JsonSerializer.Serialize(validGame, MatchHost.Json).Replace("[null,null]", "null");
            File.WriteAllText(nullNotesPath, nullNotesJson);
            Throws<InvalidDataException>(() => MatchHost.Read(nullNotesPath), "R7 null notes rejected");

            var badPendingPath = Path.Combine(root, "bad-pending.json");
            var badPendingGame = validGame with { Pending = "note/2/abc" };
            File.WriteAllText(badPendingPath, JsonSerializer.Serialize(badPendingGame, MatchHost.Json));
            Throws<InvalidDataException>(() => MatchHost.Read(badPendingPath), "R7 pending seat 2 rejected");
        }
        finally { Cleanup(root); Cleanup(rootCancel); }
    }

    private static async Task TestPreflightBudgetAndRosterChecks()
    {
        var rootTypo = NewTempRoot();
        var rootZero = NewTempRoot();
        var rootDefaultFamily = NewTempRoot();
        var rootExplicitFamily = NewTempRoot();
        try
        {
            var allShared = StandardRoster().ToDictionary(s => s.Id, _ => "shared", StringComparer.Ordinal);

            // G40.2a: PoolBudgets typo "Shared" when actual pool is "shared" must fail before any call/file.
            int typoCalls = 0;
            var typoCfg = new LeagueRunConfig(
                StandardRoster(),
                DummyLaunches(),
                MaxConcurrency: 2,
                SeatPools: allShared,
                PoolBudgets: new() { ["Shared"] = 0 },
                Rounds: [1]);
            bool typoRejected = false;
            try
            {
                await LeagueRunner.RunAsync(typoCfg, root: rootTypo,
                    customAsk: (fx, seat, action, data, ct) =>
                    {
                        Interlocked.Increment(ref typoCalls);
                        return Task.FromResult(FastReply(seat, action, data));
                    });
            }
            catch (InvalidDataException) { typoRejected = true; }
            A(typoRejected && typoCalls == 0 && !Directory.EnumerateFiles(rootTypo, "*.json").Any(), "G40.2a pool budget typo rejected preflight");

            // G40.2a: Exact match "shared" = 0 enforces zero calls and marks all fixtures BudgetExhausted.
            int zeroCalls = 0;
            var zeroCfg = typoCfg with { PoolBudgets = new() { ["shared"] = 0 } };
            var zeroRes = await LeagueRunner.RunAsync(zeroCfg, root: rootZero,
                customAsk: (fx, seat, action, data, ct) =>
                {
                    Interlocked.Increment(ref zeroCalls);
                    return Task.FromResult(FastReply(seat, action, data));
                });
            A(zeroCalls == 0 && zeroRes.HasErrors && zeroRes.Fixtures.Length == 3 &&
              zeroRes.Fixtures.All(f => f.Error == "BudgetExhausted" && f.UsedCalls == 0), "G40.2a exact shared=0 allows zero calls");

            // G40.2a: Unknown pool key against default family pools must fail preflight.
            Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(
                BaseConfig(poolBudgets: new() { ["UnknownPool"] = 1 }), false), "G40.2a unknown pool key");

            // G40.2b: Unregistered family "Other" with default families (null) must fail entire league before any call/file.
            var otherRoster = StandardRoster();
            otherRoster[0] = otherRoster[0] with { Family = "Other" };
            otherRoster[1] = otherRoster[1] with { Family = "Other" };
            int badFamilyCalls = 0;
            var badFamilyCfg = new LeagueRunConfig(otherRoster, DummyLaunches(), MaxConcurrency: 2, Rounds: [1]);
            bool badFamilyRejected = false;
            try
            {
                await LeagueRunner.RunAsync(badFamilyCfg, root: rootDefaultFamily,
                    customAsk: (fx, seat, action, data, ct) =>
                    {
                        Interlocked.Increment(ref badFamilyCalls);
                        return Task.FromResult(FastReply(seat, action, data));
                    });
            }
            catch (InvalidDataException) { badFamilyRejected = true; }
            var badStandings = JsonSerializer.SerializeToElement(MatchHost.Standings(rootDefaultFamily), MatchHost.Json).GetProperty("tenths");
            A(badFamilyRejected && badFamilyCalls == 0 && !Directory.EnumerateFiles(rootDefaultFamily, "*.json").Any() &&
              !badStandings.EnumerateObject().Any(), "G40.2b unregistered family rejected preflight with zero calls");

            // G40.2b: Explicit families including "Other" succeeds cleanly.
            var goodFamilyCfg = badFamilyCfg with { Families = ["Other", "Gemini", "Claude"] };
            var goodFamilyRes = await LeagueRunner.RunAsync(goodFamilyCfg, root: rootExplicitFamily,
                customAsk: (fx, seat, action, data, ct) => Task.FromResult(FastReply(seat, action, data)));
            A(!goodFamilyRes.HasErrors && goodFamilyRes.Fixtures.Length == 3 &&
              goodFamilyRes.Fixtures.All(f => f.Error == null && f.Points != null), "G40.2b explicit families including Other succeeds");
        }
        finally
        {
            Cleanup(rootTypo);
            Cleanup(rootZero);
            Cleanup(rootDefaultFamily);
            Cleanup(rootExplicitFamily);
        }
    }

    private static void TestConfigValidation()
    {
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(maxConcurrency: 0), false), "conc 0");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(maxConcurrency: 7), false), "conc 7");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(fixtureBudgets: new() { ["R1-M1"] = -1 }), false), "neg budget");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(fixtureBudgets: new() { ["R9-M1"] = 1 }), false), "bad fixture id");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(seatBudgets: new() { ["missing"] = 1 }), false), "bad seat id");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(rounds: [0]), false), "round 0");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(rounds: [6]), false), "round 6");
        Throws<InvalidDataException>(() => LeagueRunner.ValidateConfigCore(BaseConfig(rounds: [1, 1]), false), "dup round");
    }
}
