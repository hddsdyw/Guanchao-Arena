using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

// Player-side data only. Old four-field current.json files are version zero.
internal sealed record MemoryState(string Id, string Model, string SourceMatch, string Text,
    long Version = 0, string? Project = null);
internal sealed record MemoryChange(string Project, string Family, string MatchId, string Operation,
    DateTimeOffset At, MemoryState Before, MemoryState After, string Review)
{
    public string Summary => After.Text == Before.Text ? "原样保留" : After.Text.Length == 0 ? "已清空" :
        Before.Text.Length == 0 ? "首次写入" : After.Text.StartsWith(Before.Text, StringComparison.Ordinal) ? "追加" :
        Before.Text.StartsWith(After.Text, StringComparison.Ordinal) ? "删减" : "修订";
}

internal sealed class SeatMemory : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions StateJson = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FileStream seatLock;
    private readonly string folder, run, match, stateFile, family, project;
    private readonly HashSet<string> operations = new(StringComparer.Ordinal);
    private MemoryState current;
    private string? original;
    public MemoryState Before { get; }
    public const string Personal = "personal";

    public SeatMemory(string root, string match, string family, string id, string model, string project = Personal)
    {
        if (!Guid.TryParseExact(match, "N", out var guid) || guid == Guid.Empty || guid.ToString("N") != match)
            throw new InvalidDataException("场次编号无效");
        this.match = match;
        this.family = family;
        this.project = project;
        folder = Path.Combine(root, "Memory", family);
        Directory.CreateDirectory(folder);
        stateFile = Path.Combine(folder, "current.json");
        seatLock = File.Open(Path.Combine(folder, "seat.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            original = ReadCurrent(folder);
            if (original == null && File.Exists(VersionPath(folder, 1)))
                throw new InvalidDataException("已有历史，当前记忆指针缺失。请先核实记录。");
            Before = current = Decode(original, id, model, project);
            if (current.Version > 0)
            {
                var last = ReadVersion(folder, current.Version, family, id, model, project);
                if (last.After != current) throw new InvalidDataException("当前记忆与留档不一致");
            }
            if (Before.SourceMatch == match) throw new InvalidDataException("本场已处理");
            run = Directory.CreateDirectory(Path.Combine(root, "Runs", match, family)).FullName;
            // Refuse a second dispatch, including after restart.
            using (File.Open(Path.Combine(run, "started"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            Save(Path.Combine(run, "before.txt"), Before.Text);
            Save(Path.Combine(run, "source.txt"), Before.SourceMatch);
        }
        catch { seatLock.Dispose(); throw; }
    }

    private static string? ReadCurrent(string folder)
    {
        var path = Path.Combine(folder, "current.json");
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var r = new StreamReader(f, Utf8);
            return r.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static MemoryState Decode(string? raw, string id, string model, string project)
    {
        if (raw == null) return new(id, model, Guid.Empty.ToString("N"), "");
        var state = JsonSerializer.Deserialize<MemoryState>(raw, StateJson) ?? throw new InvalidDataException();
        if (state.Id != id || state.Model != model || state.Text == null || state.Version < 0 ||
            state.Text.EnumerateRunes().Count() > 1500 || !Guid.TryParseExact(state.SourceMatch, "N", out _) ||
            (state.Version > 0 || state.Project != null) && state.Project != project)
            throw new InvalidDataException("记忆与项目或选手不匹配");
        return state;
    }

    internal static string VersionPath(string folder, long version) =>
        Path.Combine(folder, "History", version.ToString("D12", System.Globalization.CultureInfo.InvariantCulture) + ".json");

    private static MemoryChange ReadVersion(string folder, long version, string family, string id, string model, string project)
    {
        var change = JsonSerializer.Deserialize<MemoryChange>(File.ReadAllBytes(VersionPath(folder, version)), StateJson)
                     ?? throw new InvalidDataException();
        if (change.Family != family || change.Project != project || change.Before == null || change.After == null ||
            change.After.Version != version || change.Before.Version != version - 1 || change.After.Project != project ||
            change.After.SourceMatch != change.MatchId || change.Review == null ||
            new[] { change.Before, change.After }.Any(s => s.Id != id || s.Model != model || s.Text == null ||
                s.Project != null && s.Project != project)) throw new InvalidDataException("记忆版本身份不匹配");
        return change;
    }

    // The current state is the commit marker. A staged version above it cannot enter a new match.
    public static IReadOnlyList<MemoryChange> History(string root, string family, string id, string model, string project = Personal)
    {
        var folder = Path.Combine(root, "Memory", family);
        var raw = ReadCurrent(folder);
        if (raw == null && File.Exists(VersionPath(folder, 1))) throw new InvalidDataException("缺少当前版本");
        var state = Decode(raw, id, model, project);
        var changes = new List<MemoryChange>();
        for (long n = state.Version; n > 0; --n)
        {
            var change = ReadVersion(folder, n, family, id, model, project);
            if (state != change.After) throw new InvalidDataException("记忆记录不连续");
            changes.Add(change);
            state = change.Before;
        }
        return changes;
    }

    public void Log(object entry) => File.AppendAllText(Path.Combine(run, "usage.jsonl"),
        JsonSerializer.Serialize(entry, Json) + "\n", Utf8);

    private static void Save(string path, string value, bool replace = false)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(Utf8.GetBytes(value));
                fs.Flush(true);
            }
            File.Move(tmp, path, replace);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public bool Publish(string review, string next, string operation = "review")
    {
        if (operations.Contains(operation)) return false;
        if (string.IsNullOrWhiteSpace(operation) || operation.Length > 100 || string.IsNullOrWhiteSpace(review) ||
            review.EnumerateRunes().Count() > 500 || next.EnumerateRunes().Count() > 1500 ||
            next.Length > 0 && string.IsNullOrWhiteSpace(next) ||
            (next + review).Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("复盘格式不符");
        if (ReadCurrent(folder) != original) throw new IOException("本场期间记忆被改动");
        var after = current with { SourceMatch = match, Text = next, Version = checked(current.Version + 1), Project = project };
        var change = new MemoryChange(project, family, match, operation, DateTimeOffset.UtcNow, current, after, review);
        var path = VersionPath(folder, after.Version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            // A crash after the version write, before the state replacement. Preserve the uncommitted attempt.
            if (ReadVersion(folder, after.Version, family, after.Id, after.Model, project).Before != current)
                throw new InvalidDataException("待核实的记忆版本冲突");
            File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".pending");
        }
        var state = JsonSerializer.Serialize(after, StateJson);
        Save(path, JsonSerializer.Serialize(change, StateJson));
        try
        {
            if (ReadCurrent(folder) != original) throw new IOException("本场期间记忆被改动");
            Save(stateFile, state, true);
        }
        catch
        {
            // The record never became current. Preserve it separately from committed revisions.
            File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".pending");
            throw;
        }
        original = state;
        current = after;
        operations.Add(operation);

        // The version is authoritative. Compatibility reports must never cause a second review.
        string Display(string s) => s.Length == 0 ? "（空）" : s;
        string previous = Before.SourceMatch == Guid.Empty.ToString("N") ? "无" : Before.SourceMatch;
        string report = $"{family}  /  {Before.Model}  ·  {change.Summary}  ·  第 {after.Version} 版\r\n" +
            $"本场  {match}\r\n上场  {previous}\r\n\r\n【赛前记忆】\r\n{Display(Before.Text)}\r\n\r\n" +
            $"【本人复盘】\r\n{review}\r\n\r\n【下场记忆】\r\n{Display(next)}\r\n";
        try
        {
            Save(Path.Combine(run, "review.txt"), review, true);
            Save(Path.Combine(run, "after.txt"), next, true);
            Save(Path.Combine(run, "comparison.txt"), report, true);
            Save(Path.Combine(folder, "最近更新.txt"), report, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { Log(new { state = "report-unavailable", version = after.Version }); }
            catch (Exception log) when (log is IOException or UnauthorizedAccessException) { }
        }
        return true;
    }
    public void Dispose() => seatLock.Dispose();
}
