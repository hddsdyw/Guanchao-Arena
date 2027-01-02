using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

// Portable files describe a player. Only locally installed bindings can name a program.
internal sealed record PlayerCard(string Format, string Id, string Name, string Family,
    string Model, string Adapter, string? Endpoint = null)
{
    public const string Version = "arena.player.v1";
    public Seat Identity() => new(Id, Name, Family, Model);
    public bool IsDemo() => Adapter == "offline";
    public string Channel() => Adapter switch
    {
        "offline" => "离线示例",
        "codex" => "Codex 订阅",
        "antigravity" => "Antigravity 订阅",
        "api" => "API · " + new Uri(Endpoint!).Host,
        _ => "本机自定义程序"
    };
    public void Validate()
    {
        if (Format != Version) throw new InvalidDataException("请选择 arena.player.v1 选手文件。旧版整场文件请用“整场配置”。");
        static bool Field(string value, int limit) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() &&
            value.Length <= limit && !value.Any(char.IsControl) && !value.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
        if (!Field(Id, 64) || !char.IsAsciiLetterOrDigit(Id[0]) || Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidDataException("选手 ID 以字母或数字开头，只能用英文字母、数字、横线和下划线，最长 64 位。");
        if (!Field(Name, 60)) throw new InvalidDataException("请填写选手名称，最多 60 个字符。");
        if (!Field(Family, 80) || !MatchHost.DefaultFamilies.Contains(Family))
            throw new InvalidDataException("家族应在当前候选名单内。自定义名单请使用整场配置。");
        if (!Field(Model, 100)) throw new InvalidDataException("请填写固定型号，最多 100 个字符。");
        if (Adapter is not ("offline" or "codex" or "antigravity" or "external" or "api"))
            throw new InvalidDataException("接入方式无效，请选择 offline、codex、antigravity、api 或 external。");
        if (IsDemo() != Id.StartsWith("demo-", StringComparison.OrdinalIgnoreCase) || (IsDemo() && Model != "offline-v1"))
            throw new InvalidDataException("离线示例专用 demo- 开头的 ID 和 offline-v1 型号。");
        if (Adapter == "api") ValidateEndpoint(Endpoint);
        else if (Endpoint != null) throw new InvalidDataException("只有 API 选手可以指定接口地址。");
    }

    internal static void ValidateEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 240 || !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo != "" || url.Query != "" || url.Fragment != "" ||
                !url.IsDefaultPort || url.HostNameType != UriHostNameType.Dns || url.IsLoopback ||
                !url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) ||
                endpoint != url.AbsoluteUri || endpoint.Any(c => c > 127 || c is '%' or '\\'))
                throw new InvalidDataException("请使用完整的 HTTPS Chat Completions 地址，结尾为 /chat/completions，不含凭据、参数或片段。");
    }
}

internal sealed record LocalBinding(string Id, string Family, string Model, string Adapter, string Exe, string[] Args,
    string[]? HistoryArgs = null);
internal sealed record Selection(PlayerCard Card, string? Source = null);
internal sealed record ResolvedCard(PlayerCard Card, Launch Player, Launch? History);
internal sealed record CardMatch(Config Config, string Hash, PlayerCard[] Cards)
{
    internal string ConfirmText()
    {
        string Line(int i) => $"{"甲乙"[i]}  {Cards[i].Name}   ·   {Cards[i].Family} / {Cards[i].Model}\n" +
            (Cards[i].IsDemo() ? "本机离线程序" : Cards[i].Endpoint ?? (Cards[i].Channel() + "   " + Config.Players[i].Exe));
        string cost = Cards.All(c => c.IsDemo()) ? "两席均为离线示例，不连接模型。" :
            "比赛将运行上述选手。联网选手会收到对局内容和本人的记忆，可能消耗订阅额度或按请求计费。请核对地址和本机程序。";
        return Line(0) + "\n\n" + Line(1) + "\n\n" + cost + "\n确认开始这一场比赛？";
    }

    internal Task<Game> Play(KeyRing keys, IProgress<AudienceUpdate>? progress, CancellationToken stop, string? root = null)
    {
        // Do not create a game or start either seat until both API assignments are complete.
        if (Cards.Any(c => c.Adapter == "api")) keys.Refresh();
        var secrets = new ReadOnlyMemory<byte>[2];
        for (int i = 0; i < 2; i++)
        {
            var card = Cards[i];
            if (card.Adapter != "api") continue;
            var launch = Config.Players[i];
            if (launch.Exe != Path.Combine(PlayerCards.Home, "Guanchao.Arena.exe") ||
                launch.Args is not ["--builtin-player", var packed] || PlayerCards.Parse(packed) != card)
                throw new InvalidDataException("API 接入程序与预览不符。");
            secrets[i] = keys.For(card);
        }
        return MatchHost.RunMatch(Config, Hash, root, progress, stop, initialize: (i, player, token) =>
            secrets[i].IsEmpty ? Task.CompletedTask : player.SendKey(secrets[i], token),
            spectatorHome: root == null ? PlayerCards.Home : null);
    }
}

internal static class PlayerCards
{
    internal static string Home => AppContext.BaseDirectory;
    // A card is public data only. The path is kept in the preview for revalidation, never saved.
    public static Selection Read(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机 JSON 选手文件。");
        byte[]? bytes = null;
        try
        {
            bytes = ReadLimited(path, 16384);
            int start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            using var doc = JsonDocument.Parse(bytes.AsMemory(start), new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("选手文件应只描述一名选手。");
            foreach (var f in root.EnumerateObject())
                if (f.Name is not ("format" or "id" or "name" or "family" or "model" or "adapter" or "endpoint"))
                    throw new InvalidDataException(f.Name switch
                    {
                        "seats" or "players" => "整场配置请在首页点“整场配置”。",
                        "key" or "apiKey" or "api_key" => "选手文件只放公开资料。请移除 Key，并在本机单独提供。",
                        _ => "选手文件中有不支持的字段。不要包含密钥、私人记忆、文件路径或启动参数。"
                    });
            var card = root.Deserialize<PlayerCard>(MatchHost.Json) ?? throw new InvalidDataException("选手文件为空。");
            card.Validate();
            return new(card, path);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        { throw new InvalidDataException("文件不是有效的 UTF-8 选手 JSON，请检查字段、类型和重复项。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException("无法读取选手文件，请检查文件是否存在并可访问。"); }
        finally { if (bytes != null) CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static PlayerCard Parse(string json)
    {
        var card = JsonSerializer.Deserialize<PlayerCard>(json, MatchHost.Json) ?? throw new InvalidDataException("选手文件为空。");
        card.Validate();
        return card;
    }

    internal static byte[] ReadLimited(string path, int limit)
    {
        using var s = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (s.Length is < 1 || s.Length > limit) throw new InvalidDataException($"请选择非空文件，最大 {limit / 1024} KB。");
        var data = new byte[(int)s.Length];
        s.ReadExactly(data);
        return data;
    }

    internal static ResolvedCard Resolve(Selection selection, string home)
    {
        var card = selection.Card;
        card.Validate();
        if (selection.Source != null && Read(selection.Source).Card != card)
            throw new InvalidDataException("选手文件已发生变化，请重新导入并核对。");
        if (card.Adapter is "offline" or "api")
        {
            var exe = Path.Combine(home, "Guanchao.Arena.exe");
            if (!File.Exists(exe)) throw new InvalidDataException("找不到内置选手组件，请从竞技场发布目录启动。");
            string packed = JsonSerializer.Serialize(card, MatchHost.Json);
            return new(card, new Launch(exe, ["--builtin-player", packed]), new Launch(exe, ["--player-history", packed]));
        }
        var file = Path.Combine(home, ".local", "PlayerConnections.json");
        var label = card.Channel();
        if (!File.Exists(file)) throw new InvalidDataException($"本机未安装 {label} 接入组件。请检查本机接入设置。");
        LocalBinding? slot;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(ReadLimited(file, 262144)).TrimStart('\uFEFF');
            var bindings = JsonSerializer.Deserialize<LocalBinding[]>(text, MatchHost.Json);
            if (bindings == null || bindings.Any(x => x == null)) throw new JsonException();
            slot = bindings.SingleOrDefault(x => x.Id == card.Id);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or DecoderFallbackException or UnauthorizedAccessException)
        { throw new InvalidDataException("本机接入设置无法读取或 ID 重复，请检查 PlayerConnections.json。"); }
        if (slot == null) throw new InvalidDataException($"本机没有为 {card.Id} 安装 {label} 接入组件。");
        if (slot.Family != card.Family || slot.Model != card.Model || slot.Adapter != card.Adapter)
            throw new InvalidDataException("本机绑定与选手的家族、固定型号或接入方式不符。升级型号请新建选手。");
        if (string.IsNullOrWhiteSpace(slot.Exe) || !Path.IsPathFullyQualified(slot.Exe) ||
            !slot.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(slot.Exe))
            throw new InvalidDataException($"{label} 的本地程序不存在，请检查安装位置。");
        static bool Bad(string[] args) => args == null || args.Length > 64 || args.Any(x => x == null || x.Length > 4096 || x.Contains('\0'));
        if (Bad(slot.Args) || slot.HistoryArgs != null && Bad(slot.HistoryArgs))
            throw new InvalidDataException("本机接入组件的启动参数无效。");
        return new(card, new Launch(slot.Exe, slot.Args), slot.HistoryArgs is null ? null : new Launch(slot.Exe, slot.HistoryArgs));
    }

    // No file writes, child processes, channel lookups or model calls during validation.
    internal static CardMatch Pair(ResolvedCard left, ResolvedCard right)
    {
        if (left.Card.Id == right.Card.Id) throw new InvalidDataException("甲乙使用了同一选手 ID。请选择另一名选手。");
        var config = new Config([left.Card.Identity(), right.Card.Identity()], [left.Player, right.Player]);
        MatchHost.ValidateConfig(config);
        var data = JsonSerializer.SerializeToUtf8Bytes(config, MatchHost.Json);
        return new(config, Convert.ToHexString(SHA256.HashData(data)), [left.Card, right.Card]);
    }

    internal static PlayerCard Demo(int side) => (side == 0) ?
        new(PlayerCard.Version, "demo-river", "望川", "GPT", "offline-v1", "offline") :
        new(PlayerCard.Version, "demo-tide", "听潮", "Gemini", "offline-v1", "offline");
}
