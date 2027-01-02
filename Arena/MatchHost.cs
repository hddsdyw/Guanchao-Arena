using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guanchao.Arena;

internal sealed class MatchBusyException(string matchId, Exception inner)
    : IOException($"Match {matchId} is already running.", inner)
{
    public string MatchId { get; } = matchId;
}

internal sealed record MatchProgressUpdate(string MatchId, int Seat, string Kind, int DialogueRound, int Stage, string? Text);

internal sealed record AudienceUpdate(string? Status = null, MatchItem[]? Items = null);
internal sealed record Standing(string Id, string Name, int Played, decimal Score);

internal sealed record Launch(string Exe, string[] Args);
internal sealed record Config(Seat[] Seats, Launch[] Players, string[]? Families = null, int TimeoutSeconds = 60);
internal sealed record Game(string MatchId, Seat[] Seats, string[] Families, string Rule, string ConfigHash)
{
    public string Mode => "exhibition";
    public JsonElement? Opening { get; set; }
    public List<Entry> Events { get; set; } = [];
    public int[]? Points { get; set; }
    public string?[] Notes { get; set; } = new string?[2];
    public bool[] Reviewed { get; set; } = new bool[2];
    public string? Pending { get; set; }
    public string? Error { get; set; }
    public List<string> Skipped { get; set; } = [];
    public int Stage { get; set; }
}

internal sealed class Participant : IDisposable
{
    private readonly Process child;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public const string Version = "arena.match.v1";

    public Participant(Launch launch)
    {
        var info = new ProcessStartInfo(launch.Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            WorkingDirectory = Path.GetTempPath()
        };
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(name) is string v) info.Environment[name] = v;
        foreach (var arg in launch.Args) info.ArgumentList.Add(arg);
        child = Process.Start(info) ?? throw new IOException();
        _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public async Task SendKey(ReadOnlyMemory<byte> key, CancellationToken stop)
    {
        var stream = child.StandardInput.BaseStream;
        await stream.WriteAsync("KEY "u8.ToArray(), stop);
        await stream.WriteAsync(key, stop);
        await stream.WriteAsync("\n"u8.ToArray(), stop);
        await stream.FlushAsync(stop);
    }

    public async Task<JsonElement> Ask(string matchId, string requestId, string action, object data, int seconds, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = limit.Token;
        using var cancel = token.Register(Kill);
        var request = JsonSerializer.Serialize(new { protocol = Version, matchId, requestId, action, data }, MatchHost.Json);
        await child.StandardInput.WriteLineAsync(request.AsMemory(), token);
        var buf = new char[8193];
        int count = 0;
        while (true)
        {
            if (count == buf.Length || await child.StandardOutput.ReadAsync(buf.AsMemory(count, 1), token) == 0)
                throw new InvalidDataException();
            if (buf[count] == '\n') break;
            count++;
        }
        if (count > 0 && buf[count - 1] == '\r') count--;
        if (Utf8.GetByteCount(buf, 0, count) > 8192 || Array.IndexOf(buf, '\r', 0, count) >= 0)
            throw new InvalidDataException();
        using var doc = JsonDocument.Parse(new string(buf, 0, count));
        var obj = doc.RootElement;
        if (obj.EnumerateObject().Count() != 3 || obj.GetProperty("protocol").GetString() != Version ||
            obj.GetProperty("requestId").GetString() != requestId) throw new InvalidDataException();
        return obj.GetProperty("decision").Clone();
    }
    void Kill()
    {
        try { if (!child.HasExited) child.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    public void Dispose()
    {
        try { child.StandardInput.Close(); } catch (IOException) { }
        if (!child.WaitForExit(500)) { Kill(); if (!child.WaitForExit(1500)) throw new IOException("cleanup"); }
        child.Dispose();
    }
}

internal static class MatchHost
{
    private static readonly ConcurrentDictionary<string, object> LedgerGates = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly string[] DefaultFamilies = ["GPT", "Gemini", "Claude", "DeepSeek", "Qwen", "Grok", "Kimi", "GLM"];

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    internal static string Root => Path.Combine(AppContext.BaseDirectory, ".local", "Matches");
    static string Id(string id) => Guid.ParseExact(id, "N").ToString("N");
    public static string PathFor(string id) => PathFor(id, Root);
    internal static string PathFor(string id, string root) => Path.Combine(root, Id(id) + ".json");
    static string History(string id, string root) => PathFor(id, root) + ".changes";

    private static bool IsLockSharingViolation(IOException ex)
        => ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    private static T WithLedgerLock<T>(string root, Func<T> action)
    {
        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);
        var gate = LedgerGates.GetOrAdd(fullRoot, static _ => new object());
        var budget=Guanchao.Events.RetryBudget.ForLock();
        bool onUi=SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext;
        if(!Monitor.TryEnter(gate,onUi?0:budget.Remaining))throw new IOException("本机账本繁忙，请稍后核对。");
        try
        {
            var lockPath = Path.Combine(fullRoot, "ledger.lock");
            FileStream? fileLock = null;
            while (fileLock == null)
            {
                try
                {
                    fileLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException ex) when (!onUi && IsLockSharingViolation(ex))
                {
                    int delay=budget.Take(default);
                    if(delay<0)throw;
                    Thread.Sleep(delay);
                    if(budget.Remaining==0)throw;
                }
            }
            using (fileLock)
            {
                return action();
            }
        }
        finally {Monitor.Exit(gate);}
    }

    private static void WithLedgerLock(string root, Action action)
        => WithLedgerLock(root, () => { action(); return 0; });

    private static FileStream AcquireMatchLock(string matchId, string root)
    {
        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);
        var id = Id(matchId);
        var lockPath = Path.Combine(fullRoot, id + ".lock");
        try
        {
            return File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (IsLockSharingViolation(ex))
        {
            throw new MatchBusyException(id, ex);
        }
    }

    static void WriteUnlocked(string path, object data)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, Json);
                stream.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            throw;
        }
    }

    internal static Game ReadReplay(string path)
    {
        var full = Path.GetFullPath(path);
        var rootFull = Path.GetFullPath(Root);
        byte[] bytes = string.Equals(Path.GetDirectoryName(full), rootFull, StringComparison.OrdinalIgnoreCase)
            ? WithLedgerLock(rootFull, () => ReadRawBytes(full))
            : ReadRawBytes(full);
        return ParseGame(bytes);
    }

    private const int MaxGameBytes = 2000000;

    private static byte[] ReadRawBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[MaxGameBytes + 1];
        int total = 0;
        while (total < buf.Length)
        {
            int read = fs.Read(buf, total, buf.Length - total);
            if (read == 0) break;
            total += read;
        }
        if (total > MaxGameBytes) throw new InvalidDataException();
        var bytes = new byte[total];
        Buffer.BlockCopy(buf, 0, bytes, 0, total);
        return bytes;
    }

    private static Game ParseGame(byte[] bytes)
    {
        var game = JsonSerializer.Deserialize<Game>(bytes, Json) ?? throw new InvalidDataException();
        _ = Id(game.MatchId);
        _ = new Match(game.Seats, 0, game.Families);
        if (game.Notes is not { Length: 2 } || game.Reviewed is not { Length: 2 } ||
            game.Events is null || game.Skipped is null || game.Events.Count > 68 ||
            game.Events.Any(e => e is null || e.Seat is not (0 or 1) || e.Text == null) ||
            game.Points is { Length: not 2 } || game.Rule != "R01-R15.v1")
            throw new InvalidDataException();
        if (game.Pending is { } pending)
        {
            var parts = pending.Split('/');
            if (parts.Length != 3 || parts[0] is not ("seal" or "guess" or "turn" or "note" or "review") ||
                parts[1] is not ("0" or "1") || string.IsNullOrEmpty(parts[2]))
                throw new InvalidDataException();
        }
        return game;
    }

    internal static Game Read(string path) => ParseGame(ReadRawBytes(path));

    static IEnumerable<Game> GamesUnlocked(string root)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*.json")
            .Where(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(Read);
    }

    static Correction[] ChangesUnlocked(string id, string root)
    {
        var path = History(id, root);
        return File.Exists(path) ? JsonSerializer.Deserialize<Correction[]>(File.ReadAllBytes(path), Json)! : [];
    }

    public static Standing[] Rankings(string? root = null)
    {
        var effectiveRoot = root ?? Root;
        return WithLedgerLock(effectiveRoot, () =>
        {
            var games = GamesUnlocked(effectiveRoot).Where(g => g.Points != null).ToArray();
            var scores = Archive.Totals(games, games.SelectMany(g => ChangesUnlocked(g.MatchId, effectiveRoot)));
            return games.DistinctBy(x => x.MatchId).SelectMany(x => x.Seats).GroupBy(s => s.Id)
                .Select(p => new Standing(p.Key, p.First().Name, p.Count(), scores[p.Key] / 10m))
                .OrderByDescending(p => p.Score).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        });
    }

    public static string Board(string? root = null) =>
        "本机展示局 · 选手累计积分（含裁判更正）" + Environment.NewLine +
        string.Join(Environment.NewLine, Rankings(root).Select(t => $"{t.Id}    {t.Score} 分"));

    public static object Standings(string? root = null)
    {
        var effectiveRoot = root ?? Root;
        return WithLedgerLock(effectiveRoot, () =>
        {
            var games = GamesUnlocked(effectiveRoot).ToArray();
            var history = games.SelectMany(g => ChangesUnlocked(g.MatchId, effectiveRoot)).ToArray();
            return (object)new { tenths = Archive.Totals(games, history), history };
        });
    }

    public static Correction Correct(string id, int expected, int a, int b, string reason, string? root = null)
    {
        var effectiveRoot = root ?? Root;
        return WithLedgerLock(effectiveRoot, () =>
        {
            var g = Read(PathFor(id, effectiveRoot));
            var history = ChangesUnlocked(id, effectiveRoot).ToList();
            if (expected != history.Count + 1 || a is < -5 or > 20 || b is < -5 or > 20 ||
                string.IsNullOrWhiteSpace(reason) || reason.Length > 500) throw new InvalidDataException();
            var change = new Correction(id, expected + 1, Archive.Latest(g, history), [a, b], reason);
            history.Add(change);
            WriteUnlocked(History(id, effectiveRoot), history);
            return change;
        });
    }

    internal static string[] ValidateConfig(Config cfg, bool requirePlayersExist = true)
    {
        if (cfg.TimeoutSeconds is < 1 or > 60 || cfg.Players == null || cfg.Players.Length != 2)
            throw new InvalidDataException("选手配置无效");
        if (requirePlayersExist && cfg.Players.Any(p => p == null || !Path.IsPathFullyQualified(p.Exe) ||
            !p.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(p.Exe) || p.Args == null))
            throw new InvalidDataException("选手配置无效");
        string[] pool = (cfg.Families ?? DefaultFamilies).ToArray();
        if (pool.Length > 128 || pool.Any(s => s == null || s.Length > 80 || s != s.Trim() || s.Any(char.IsControl)))
            throw new InvalidDataException("名单无效");
        _ = new Match(cfg.Seats, 0, pool);
        if (cfg.Seats.Any(s => new[] { s.Id, s.Name, s.Family, s.Model }.Any(v => v.Length > 100 || v != v.Trim() || v.Any(char.IsControl))))
            throw new InvalidDataException("身份字段无效");
        return pool;
    }

    public static Task<Game> Start(string configPath, IProgress<AudienceUpdate>? progress, CancellationToken token,
        string? resume = null, string? skip = null)
    {
        var bytes = File.ReadAllBytes(configPath);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var cfg = JsonSerializer.Deserialize<Config>(Encoding.UTF8.GetString(bytes).TrimStart((char)0xFEFF), Json)
            ?? throw new InvalidDataException("选手配置无效");
        return RunMatch(cfg, hash, null, progress, token, resume, skip, spectatorHome: PlayerCards.Home);
    }

    internal static async Task<Game> RunMatch(
        Config cfg,
        string configHash,
        string? root,
        IProgress<AudienceUpdate>? progress,
        CancellationToken token,
        string? resume = null,
        string? skip = null,
        Func<int, string, object, Func<CancellationToken, Task<JsonElement>>, Task<JsonElement>>? dispatch = null,
        Func<int, string, object, CancellationToken, Task<JsonElement>>? customAsk = null,
        string? explicitMatchId = null,
        Action<MatchProgressUpdate>? onUpdate = null,
        Func<int, Participant, CancellationToken, Task>? initialize = null,
        string? spectatorHome = null)
    {
        var pool = ValidateConfig(cfg, requirePlayersExist: customAsk == null);
        RandomNumberGenerator.Shuffle(pool.AsSpan());
        var effectiveRoot = root ?? Root;
        var matchId = resume != null ? Id(resume) : explicitMatchId != null ? Id(explicitMatchId) : Guid.NewGuid().ToString("N");

        using var matchLock = AcquireMatchLock(matchId, effectiveRoot);
        var game = WithLedgerLock(effectiveRoot, () =>
        {
            var g = resume == null
                ? new Game(matchId, cfg.Seats, pool, "R01-R15.v1", configHash)
                : Read(PathFor(matchId, effectiveRoot));
            if (resume != null && (g.MatchId != matchId || g.ConfigHash != configHash || g.Points == null ||
                g.Reviewed.All(v => v) || !g.Seats.SequenceEqual(cfg.Seats)))
                throw new InvalidDataException("只能恢复原配置的未完成赛后任务");
            foreach (var s in GamesUnlocked(effectiveRoot).SelectMany(x => x.Seats))
                if (cfg.Seats.Any(x => x.Id == s.Id && (s.Family != x.Family || s.Model != x.Model)))
                    throw new InvalidDataException("型号或家族已变化，请新建选手 ID");
            if (g.Pending != null)
            {
                if (skip != g.Pending) throw new InvalidOperationException("未决调用不能重发");
                var parts = skip.Split('/');
                if (parts.Length != 3 || parts[1] is not ("0" or "1")) throw new InvalidDataException("未决调用格式无效");
                var who = int.Parse(parts[1]);
                if (parts[0] == "note") g.Notes[who] = "";
                else if (parts[0] == "review") g.Reviewed[who] = true;
                else throw new InvalidOperationException();
                g.Skipped.Add(skip);
                g.Pending = null;
            }
            else if (skip != null) throw new InvalidOperationException();
            g.Error = null;
            WriteUnlocked(PathFor(g.MatchId, effectiveRoot), g);
            return g;
        });

        // Leagues can use the default ledger too. Only individual match entry
        // points opt into checking the local public channel.
        var audience = spectatorHome == null ? null : AudienceLink.Begin(spectatorHome, game, resume != null);
        void Persist() => WithLedgerLock(effectiveRoot, () => WriteUnlocked(PathFor(game.MatchId, effectiveRoot), game));
        void TryPersist()
        {
            try { Persist(); }
            catch (Exception pe) when (pe is IOException or UnauthorizedAccessException) { }
        }
        var clients = new Participant?[2];
        int shown = game.Events.Count;
        void Save()
        {
            game.Pending = null;
            Persist();
            audience?.Publish(game);
            // Take an immutable public snapshot here, before a later decision can mutate the game.
            progress?.Report(new(Items: Archive.Timeline(game, judge: false)));
            if (onUpdate == null) return;
            foreach (var e in game.Events.Skip(shown))
            {
                if (e.Kind == "say")
                {
                    onUpdate?.Invoke(new MatchProgressUpdate(game.MatchId, e.Seat, "say", e.Round, game.Stage, e.Text));
                }
                else
                {
                    onUpdate?.Invoke(new MatchProgressUpdate(game.MatchId, e.Seat, "state", e.Round, game.Stage, e.Kind));
                }
            }
            shown = game.Events.Count;
        }
        static string TurnStatus(char who, object data)
        {
            var prompt = JsonSerializer.SerializeToElement(data, Json);
            var round = prompt.GetProperty("round").GetInt32();
            var stage = prompt.GetProperty("stage").GetInt32();
            var overtime = stage == 0 ? "" : $"第 {stage} 次加赛  ·  ";
            var action = prompt.GetProperty("finalOnly").GetBoolean() ? "正在密封决定" : "正在行动";
            return $"{overtime}第 {round} 轮  ·  {who} {action}";
        }
        async Task<JsonElement> Ask(int seat, string action, object data)
        {
            async Task<JsonElement> ExecuteSend(CancellationToken callToken)
            {
                callToken.ThrowIfCancellationRequested();
                var request = Guid.NewGuid().ToString("N");
                game.Pending = $"{action}/{seat}/{request}";
                Persist();
                int currentRound = game.Events.Count > 0 ? game.Events[^1].Round : 0;
                onUpdate?.Invoke(new MatchProgressUpdate(game.MatchId, seat, "acting", currentRound, game.Stage, action));
                if (progress != null)
                {
                    var who = "甲乙"[seat];
                    string status = action switch
                    {
                        "seal" => $"先手争夺  ·  {who} 正在密封报数",
                        "guess" => $"报数已锁定  ·  {who} 正在猜先手",
                        "turn" => TurnStatus(who, data),
                        "note" => $"本场已结算  ·  {who} 正在留言",
                        "review" => $"双方留言已公开  ·  {who} 正在独立复盘",
                        _ => "准备比赛"
                    };
                    progress.Report(new(status));
                }
                if (customAsk != null)
                    return await customAsk(seat, action, data, callToken);
                var player = clients[seat];
                if (player == null)
                {
                    player = clients[seat] = new Participant(cfg.Players[seat]);
                    if (initialize != null) await initialize(seat, player, callToken);
                }
                return await player.Ask(game.MatchId, request, action, data, cfg.TimeoutSeconds, callToken);
            }
            if (dispatch != null)
                return await dispatch(seat, action, data, ExecuteSend);
            return await ExecuteSend(token);
        }
        try { await Runner.Run(game, Ask, Save); }
        catch (BudgetExhaustedException) { game.Error = "BudgetExhausted"; TryPersist(); }
        catch (Exception e) { game.Error = token.IsCancellationRequested ? "Cancelled" : e.GetType().Name; TryPersist(); }
        finally
        {
            foreach (var p in clients)
                try { p?.Dispose(); } catch (Exception) { game.Error = "CleanupFailed"; }
            if (game.Error == "CleanupFailed") TryPersist();
        }
        audience?.Publish(game, final: true);
        int finalRound = game.Events.Count > 0 ? game.Events[^1].Round : 0;
        onUpdate?.Invoke(new MatchProgressUpdate(game.MatchId, -1, game.Error == null ? "completed" : "error", finalRound, game.Stage, game.Error));
        return game;
    }
}
