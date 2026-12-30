using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

internal sealed class BudgetExhaustedException(string scope, string target)
    : InvalidOperationException($"Budget exhausted ({scope}: {target}).");

internal sealed record LeagueRunConfig(
    Seat[] Seats,
    Launch[] Players,
    string[]? Families = null,
    int TimeoutSeconds = 60,
    bool RequireThreeMirrors = true,
    int MaxConcurrency = 2,
    int? PoolConcurrency = null,
    int? FixtureCallLimit = null,
    Dictionary<string, int>? FixtureBudgets = null,
    Dictionary<string, int>? SeatBudgets = null,
    Dictionary<string, int>? PoolBudgets = null,
    Dictionary<string, string>? SeatPools = null,
    int[]? Rounds = null);

internal sealed record BudgetSnapshot(int Used, int Uncertain, int? Limit);

internal sealed record FixtureRunResult(
    string FixtureId,
    int ScheduleRound,
    int Slot,
    string MatchId,
    int DialogueRound,
    int Stage,
    string Status,
    int UsedCalls,
    int UncertainCalls,
    int[]? Points,
    string? Error);

internal sealed record FixtureProgressEvent(
    string FixtureId,
    int ScheduleRound,
    int Slot,
    string MatchId,
    int SeatIndex,
    string Kind,
    int DialogueRound,
    int Stage,
    string? Text,
    Game? CompletedGame = null);

internal sealed record LeagueRunResult(
    string Protocol,
    LeagueSchedule Schedule,
    FixtureRunResult[] Fixtures,
    int PeakActiveCalls,
    Dictionary<string, BudgetSnapshot> FixtureBudgets,
    Dictionary<string, BudgetSnapshot> SeatBudgets,
    Dictionary<string, BudgetSnapshot> PoolBudgets,
    bool HasErrors);

internal sealed class LeagueCoordinator
{
    private sealed class BudgetCounter
    {
        public int Reserved;
        public int Used;
        public int Uncertain;
        public int? Limit;
        public BudgetSnapshot Snapshot() => new(Used, Uncertain, Limit);
    }

    private sealed record Reservation(string FixtureId, string SeatId, string PoolKey);
    private sealed record SlotWaiter(string SeatId, string PoolKey, TaskCompletionSource<bool> Tcs);
    private sealed record PauseWaiter(string FixtureId, TaskCompletionSource<bool> Tcs);

    private readonly object _gate = new();
    private readonly int _maxConcurrency;
    private readonly int _poolConcurrency;
    private readonly int? _fixtureCallLimit;
    private readonly Dictionary<string, string> _seatPools;
    private readonly Dictionary<string, BudgetCounter> _fixtureBudgets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BudgetCounter> _seatBudgets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BudgetCounter> _poolBudgets = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Reservation> _reservations = new();
    private readonly Dictionary<string, int> _poolActive = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeSeats = new(StringComparer.Ordinal);
    private readonly List<SlotWaiter> _slotWaiters = [];
    private readonly HashSet<string> _pausedFixtures = new(StringComparer.Ordinal);
    private readonly List<PauseWaiter> _pauseWaiters = [];
    private bool _globalPaused;
    private int _globalActive;
    private int _peakActive;
    private long _nextReservationId;

    public LeagueCoordinator(LeagueRunConfig cfg)
    {
        LeagueRunner.ValidateConfigCore(cfg, requirePlayersExist: false);
        _maxConcurrency = cfg.MaxConcurrency;
        _poolConcurrency = cfg.PoolConcurrency ?? cfg.MaxConcurrency;
        _fixtureCallLimit = cfg.FixtureCallLimit;
        _seatPools = cfg.Seats.ToDictionary(
            s => s.Id,
            s => cfg.SeatPools != null && cfg.SeatPools.TryGetValue(s.Id, out var p) ? p : s.Family,
            StringComparer.Ordinal);

        for (int r = 1; r <= League.RoundCount; r++)
            for (int s = 1; s <= League.MatchesPerRound; s++)
            {
                var id = $"R{r}-M{s}";
                int? limit = cfg.FixtureBudgets != null && cfg.FixtureBudgets.TryGetValue(id, out var fl)
                    ? fl
                    : _fixtureCallLimit;
                _fixtureBudgets[id] = new BudgetCounter { Limit = limit };
            }

        foreach (var seat in cfg.Seats)
        {
            int? limit = cfg.SeatBudgets != null && cfg.SeatBudgets.TryGetValue(seat.Id, out var sl) ? sl : null;
            _seatBudgets[seat.Id] = new BudgetCounter { Limit = limit };
            var pool = _seatPools[seat.Id];
            if (!_poolBudgets.ContainsKey(pool))
            {
                int? pl = cfg.PoolBudgets != null && cfg.PoolBudgets.TryGetValue(pool, out var pv) ? pv : null;
                _poolBudgets[pool] = new BudgetCounter { Limit = pl };
            }
        }
    }

    public int PeakActiveCalls
    {
        get { lock (_gate) return _peakActive; }
    }

    public bool IsFixturePaused(string fixtureId)
    {
        lock (_gate) return _globalPaused || _pausedFixtures.Contains(fixtureId);
    }

    public void PauseFixture(string fixtureId)
    {
        lock (_gate) _pausedFixtures.Add(fixtureId);
    }

    public void ResumeFixture(string fixtureId)
    {
        List<TaskCompletionSource<bool>>? toWake = null;
        lock (_gate)
        {
            _pausedFixtures.Remove(fixtureId);
            if (!_globalPaused)
            {
                for (int i = _pauseWaiters.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_pauseWaiters[i].FixtureId, fixtureId, StringComparison.Ordinal))
                    {
                        (toWake ??= []).Add(_pauseWaiters[i].Tcs);
                        _pauseWaiters.RemoveAt(i);
                    }
                }
            }
        }
        Signal(toWake);
    }

    public void PauseAll()
    {
        lock (_gate) _globalPaused = true;
    }

    public void ResumeAll()
    {
        List<TaskCompletionSource<bool>>? toWake = null;
        lock (_gate)
        {
            _globalPaused = false;
            for (int i = _pauseWaiters.Count - 1; i >= 0; i--)
            {
                if (!_pausedFixtures.Contains(_pauseWaiters[i].FixtureId))
                {
                    (toWake ??= []).Add(_pauseWaiters[i].Tcs);
                    _pauseWaiters.RemoveAt(i);
                }
            }
        }
        Signal(toWake);
    }

    public Dictionary<string, BudgetSnapshot> FixtureBudgetSnapshot()
    {
        lock (_gate) return _fixtureBudgets.ToDictionary(kv => kv.Key, kv => kv.Value.Snapshot(), StringComparer.Ordinal);
    }

    public Dictionary<string, BudgetSnapshot> SeatBudgetSnapshot()
    {
        lock (_gate) return _seatBudgets.ToDictionary(kv => kv.Key, kv => kv.Value.Snapshot(), StringComparer.Ordinal);
    }

    public Dictionary<string, BudgetSnapshot> PoolBudgetSnapshot()
    {
        lock (_gate) return _poolBudgets.ToDictionary(kv => kv.Key, kv => kv.Value.Snapshot(), StringComparer.Ordinal);
    }

    public BudgetSnapshot GetFixtureBudget(string fixtureId)
    {
        lock (_gate)
            return _fixtureBudgets.TryGetValue(fixtureId, out var c) ? c.Snapshot() : new BudgetSnapshot(0, 0, _fixtureCallLimit);
    }

    public async Task<JsonElement> DispatchAsync(
        string fixtureId,
        string seatId,
        Func<CancellationToken, Task<JsonElement>> send,
        CancellationToken token)
    {
        var poolKey = _seatPools.TryGetValue(seatId, out var pk) ? pk : seatId;
        while (true)
        {
            await WaitIfPausedAsync(fixtureId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            await AcquireSlotAsync(seatId, poolKey, token).ConfigureAwait(false);
            try
            {
                if (IsFixturePaused(fixtureId)) continue;
                token.ThrowIfCancellationRequested();

                if (!TryReserve(fixtureId, seatId, poolKey, out var resId, out var scope, out var target))
                    throw new BudgetExhaustedException(scope, target);

                try
                {
                    var result = await send(token).ConfigureAwait(false);
                    Settle(resId, uncertain: false);
                    return result;
                }
                catch
                {
                    Settle(resId, uncertain: true);
                    throw;
                }
            }
            finally
            {
                ReleaseSlot(seatId, poolKey);
            }
        }
    }

    private async Task WaitIfPausedAsync(string fixtureId, CancellationToken token)
    {
        PauseWaiter waiter;
        lock (_gate)
        {
            if (!_globalPaused && !_pausedFixtures.Contains(fixtureId)) return;
            waiter = new PauseWaiter(fixtureId, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pauseWaiters.Add(waiter);
        }
        using var reg = token.Register(() =>
        {
            bool removed;
            lock (_gate) removed = _pauseWaiters.Remove(waiter);
            if (removed) waiter.Tcs.TrySetCanceled(token);
        });
        await waiter.Tcs.Task.ConfigureAwait(false);
    }

    private bool TryReserve(string fixtureId, string seatId, string poolKey, out long resId, out string scope, out string target)
    {
        lock (_gate)
        {
            var fc = GetOrAdd(_fixtureBudgets, fixtureId, _fixtureCallLimit);
            var sc = GetOrAdd(_seatBudgets, seatId, null);
            var pc = GetOrAdd(_poolBudgets, poolKey, null);

            if (fc.Limit is int fl && fc.Reserved + fc.Used + fc.Uncertain + 1 > fl)
            {
                resId = 0; scope = "fixture"; target = fixtureId; return false;
            }
            if (sc.Limit is int sl && sc.Reserved + sc.Used + sc.Uncertain + 1 > sl)
            {
                resId = 0; scope = "seat"; target = seatId; return false;
            }
            if (pc.Limit is int pl && pc.Reserved + pc.Used + pc.Uncertain + 1 > pl)
            {
                resId = 0; scope = "pool"; target = poolKey; return false;
            }

            fc.Reserved++;
            sc.Reserved++;
            pc.Reserved++;
            resId = ++_nextReservationId;
            _reservations[resId] = new Reservation(fixtureId, seatId, poolKey);
            scope = "";
            target = "";
            return true;
        }
    }

    private void Settle(long resId, bool uncertain)
    {
        lock (_gate)
        {
            if (!_reservations.Remove(resId, out var r)) return;
            var fc = _fixtureBudgets[r.FixtureId];
            var sc = _seatBudgets[r.SeatId];
            var pc = _poolBudgets[r.PoolKey];
            fc.Reserved--; sc.Reserved--; pc.Reserved--;
            if (uncertain)
            {
                fc.Uncertain++; sc.Uncertain++; pc.Uncertain++;
            }
            else
            {
                fc.Used++; sc.Used++; pc.Used++;
            }
        }
    }

    private async Task AcquireSlotAsync(string seatId, string poolKey, CancellationToken token)
    {
        SlotWaiter waiter;
        lock (_gate)
        {
            if (TryTakeSlotLocked(seatId, poolKey)) return;
            waiter = new SlotWaiter(seatId, poolKey, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            _slotWaiters.Add(waiter);
        }
        using var reg = token.Register(() =>
        {
            bool removed;
            lock (_gate) removed = _slotWaiters.Remove(waiter);
            if (removed) waiter.Tcs.TrySetCanceled(token);
        });
        await waiter.Tcs.Task.ConfigureAwait(false);
    }

    private bool TryTakeSlotLocked(string seatId, string poolKey)
    {
        int poolCount = _poolActive.GetValueOrDefault(poolKey);
        if (_globalActive >= _maxConcurrency || poolCount >= _poolConcurrency || _activeSeats.Contains(seatId))
            return false;
        _globalActive++;
        if (_globalActive > _peakActive) _peakActive = _globalActive;
        _poolActive[poolKey] = poolCount + 1;
        _activeSeats.Add(seatId);
        return true;
    }

    private void ReleaseSlot(string seatId, string poolKey)
    {
        List<TaskCompletionSource<bool>>? toWake = null;
        lock (_gate)
        {
            _globalActive--;
            int nextPool = _poolActive[poolKey] - 1;
            if (nextPool == 0) _poolActive.Remove(poolKey);
            else _poolActive[poolKey] = nextPool;
            _activeSeats.Remove(seatId);

            // Fair FIFO wake-up: claim slot under lock before signalling waiter.
            for (int i = 0; i < _slotWaiters.Count; )
            {
                var w = _slotWaiters[i];
                if (TryTakeSlotLocked(w.SeatId, w.PoolKey))
                {
                    _slotWaiters.RemoveAt(i);
                    (toWake ??= []).Add(w.Tcs);
                }
                else
                {
                    i++;
                }
            }
        }
        Signal(toWake);
    }

    private static BudgetCounter GetOrAdd(Dictionary<string, BudgetCounter> map, string key, int? defaultLimit)
    {
        if (!map.TryGetValue(key, out var c))
        {
            c = new BudgetCounter { Limit = defaultLimit };
            map[key] = c;
        }
        return c;
    }

    private static void Signal(List<TaskCompletionSource<bool>>? list)
    {
        if (list == null) return;
        foreach (var tcs in list) tcs.TrySetResult(true);
    }
}

internal static class LeagueRunner
{
    public const string RunProtocol = "arena.league.run.v1";
    private const long MaxConfigBytes = 65536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool IsValidFixtureId(string? id)
        => id is { Length: 5 } && id[0] == 'R' && id[1] is >= '1' and <= '5' && id[2] == '-' && id[3] == 'M' && id[4] is >= '1' and <= '3';

    private static bool IsValidLabel(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 100 && value == value.Trim() &&
           !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    internal static int[] ValidateConfigCore(LeagueRunConfig cfg, bool requirePlayersExist)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        League.ValidateRoster(cfg.Seats, cfg.RequireThreeMirrors);
        if (cfg.Players == null || cfg.Players.Length != League.FixedPlayerCount)
            throw new InvalidDataException("Need exactly 6 player launches.");
        if (requirePlayersExist && cfg.Players.Any(p => p == null || !Path.IsPathFullyQualified(p.Exe) ||
            !p.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(p.Exe) || p.Args == null))
            throw new InvalidDataException("Invalid player launch config.");
        if (cfg.TimeoutSeconds is < 1 or > 60)
            throw new InvalidDataException("TimeoutSeconds must be 1..60.");
        if (cfg.MaxConcurrency is < 1 or > League.FixedPlayerCount)
            throw new InvalidDataException("MaxConcurrency must be 1..6.");
        int poolConc = cfg.PoolConcurrency ?? cfg.MaxConcurrency;
        if (poolConc is < 1 or > League.FixedPlayerCount)
            throw new InvalidDataException("PoolConcurrency must be 1..6.");
        if (cfg.FixtureCallLimit is < 0)
            throw new InvalidDataException("FixtureCallLimit cannot be negative.");

        var seatIds = cfg.Seats.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        if (cfg.FixtureBudgets != null)
            foreach (var (k, v) in cfg.FixtureBudgets)
                if (!IsValidFixtureId(k) || v < 0)
                    throw new InvalidDataException($"Invalid fixture budget: {k}");
        if (cfg.SeatBudgets != null)
            foreach (var (k, v) in cfg.SeatBudgets)
                if (!seatIds.Contains(k) || v < 0)
                    throw new InvalidDataException($"Invalid seat budget: {k}");
        if (cfg.SeatPools != null)
            foreach (var (k, v) in cfg.SeatPools)
                if (!seatIds.Contains(k) || !IsValidLabel(v))
                    throw new InvalidDataException($"Invalid seat pool: {k}");
        var activePools = cfg.Seats
            .Select(s => cfg.SeatPools != null && cfg.SeatPools.TryGetValue(s.Id, out var p) ? p : s.Family)
            .ToHashSet(StringComparer.Ordinal);
        if (cfg.PoolBudgets != null)
            foreach (var (k, v) in cfg.PoolBudgets)
                if (!IsValidLabel(k) || !activePools.Contains(k) || v < 0)
                    throw new InvalidDataException($"Invalid pool budget: {k}");

        var effectiveFamilies = cfg.Families ?? MatchHost.DefaultFamilies;
        if (effectiveFamilies.Length == 0 || effectiveFamilies.Length > 128 ||
            effectiveFamilies.Any(f => !IsValidLabel(f) || f.Length > 80))
            throw new InvalidDataException("Invalid families pool.");
        var familySet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in effectiveFamilies)
            if (!familySet.Add(f)) throw new InvalidDataException("Duplicate family in pool.");
        if (cfg.Seats.Any(s => !familySet.Contains(s.Family)))
            throw new InvalidDataException("Seat family missing from pool.");

        int[] rounds = cfg.Rounds ?? [1, 2, 3, 4, 5];
        if (rounds.Length == 0 || rounds.Any(r => r is < 1 or > League.RoundCount) ||
            rounds.Distinct().Count() != rounds.Length)
            throw new InvalidDataException("Rounds must be non-empty distinct integers in 1..5.");
        return rounds.OrderBy(r => r).ToArray();
    }

    public static async Task<LeagueRunResult> RunAsync(
        LeagueRunConfig cfg,
        LeagueCoordinator? coordinator = null,
        string? root = null,
        CancellationToken token = default,
        Func<string, int, string, object, CancellationToken, Task<JsonElement>>? customAsk = null,
        Action<FixtureProgressEvent>? onProgress = null)
    {
        var roundsToRun = ValidateConfigCore(cfg, requirePlayersExist: customAsk == null);
        var schedule = League.Generate(cfg.Seats, cfg.RequireThreeMirrors);
        var coord = coordinator ?? new LeagueCoordinator(cfg);
        var playerBySeat = new Dictionary<string, Launch>(StringComparer.Ordinal);
        for (int i = 0; i < cfg.Seats.Length; i++)
            playerBySeat[cfg.Seats[i].Id] = cfg.Players[i];

        var results = new List<FixtureRunResult>(roundsToRun.Length * League.MatchesPerRound);
        foreach (var roundNum in roundsToRun)
        {
            if (token.IsCancellationRequested) break;
            var round = schedule.Rounds[roundNum - 1];
            var tasks = round.Fixtures.Select(async fx =>
            {
                if (token.IsCancellationRequested)
                {
                    onProgress?.Invoke(new FixtureProgressEvent(fx.FixtureId, fx.ScheduleRound, fx.Slot, "", -1, "error", 0, 0, "Cancelled"));
                    return new FixtureRunResult(fx.FixtureId, fx.ScheduleRound, fx.Slot, "", 0, 0, "Cancelled", 0, 0, null, "Cancelled");
                }
                try
                {
                    var matchCfg = new Config(
                        fx.Seats,
                        [playerBySeat[fx.Seats[0].Id], playerBySeat[fx.Seats[1].Id]],
                        cfg.Families,
                        cfg.TimeoutSeconds);
                    var cfgBytes = JsonSerializer.SerializeToUtf8Bytes(matchCfg, MatchHost.Json);
                    var cfgHash = Convert.ToHexString(SHA256.HashData(cfgBytes));
                    Func<int, string, object, CancellationToken, Task<JsonElement>>? askHook = customAsk == null
                        ? null
                        : (seatIdx, action, data, ct) => customAsk(fx.FixtureId, seatIdx, action, data, ct);

                    var game = await MatchHost.RunMatch(
                        matchCfg,
                        cfgHash,
                        root,
                        progress: null,
                        token,
                        dispatch: (seatIdx, action, data, send) =>
                            coord.DispatchAsync(fx.FixtureId, fx.Seats[seatIdx].Id, send, token),
                        customAsk: askHook,
                        onUpdate: u => onProgress?.Invoke(new FixtureProgressEvent(
                            fx.FixtureId, fx.ScheduleRound, fx.Slot, u.MatchId, u.Seat, u.Kind, u.DialogueRound, u.Stage, u.Text))).ConfigureAwait(false);

                    var budget = coord.GetFixtureBudget(fx.FixtureId);
                    int dialogueRound = game.Events.Count > 0 ? game.Events[^1].Round : 0;
                    onProgress?.Invoke(new FixtureProgressEvent(
                        fx.FixtureId, fx.ScheduleRound, fx.Slot, game.MatchId, -1,
                        game.Error == null ? "completed" : "error", dialogueRound, game.Stage, game.Error, game));
                    return new FixtureRunResult(
                        fx.FixtureId,
                        fx.ScheduleRound,
                        fx.Slot,
                        game.MatchId,
                        dialogueRound,
                        game.Stage,
                        game.Error ?? "Completed",
                        budget.Used,
                        budget.Uncertain,
                        game.Points,
                        game.Error);
                }
                catch (Exception ex)
                {
                    var budget = coord.GetFixtureBudget(fx.FixtureId);
                    var err = token.IsCancellationRequested ? "Cancelled" : ex.GetType().Name;
                    onProgress?.Invoke(new FixtureProgressEvent(fx.FixtureId, fx.ScheduleRound, fx.Slot, "", -1, "error", 0, 0, err));
                    return new FixtureRunResult(fx.FixtureId, fx.ScheduleRound, fx.Slot, "", 0, 0, err, budget.Used, budget.Uncertain, null, err);
                }
            });
            results.AddRange(await Task.WhenAll(tasks).ConfigureAwait(false));
        }

        return new LeagueRunResult(
            RunProtocol,
            schedule,
            results.ToArray(),
            coord.PeakActiveCalls,
            coord.FixtureBudgetSnapshot(),
            coord.SeatBudgetSnapshot(),
            coord.PoolBudgetSnapshot(),
            results.Any(r => r.Error != null));
    }

    public static Task<LeagueRunResult> RunFromFile(string path, CancellationToken token)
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
        var cfg = JsonSerializer.Deserialize<LeagueRunConfig>(text, MatchHost.Json)
            ?? throw new InvalidDataException("League run config required.");
        return RunAsync(cfg, token: token);
    }
}
