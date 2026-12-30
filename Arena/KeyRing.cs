using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

// Only a user-chosen absolute file location can be remembered. No values or derived
// secret identifiers are part of a player card, config hash, process arguments or log.
internal sealed class KeyRing : IDisposable
{
    private readonly string pointer;
    private Dictionary<(string Endpoint, string? Id), byte[]> values = new();
    private string? source;
    public int Count => values.Count;
    public bool Remembered { get; private set; }
    public bool FromFile => source != null;
    public string Status => Count == 0 ? Remembered ? "清单不可用，请重新选择文件" : "尚未载入密钥" :
        $"已载入 {Count} 把密钥  ·  " + (Remembered ? "已记住文件位置" : "仅本次运行");
    internal static string DefaultPointer => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guanchao", "Arena", "key-source.txt");

    public KeyRing(string? location = null)
    {
        pointer = location ?? DefaultPointer;
        if (!Path.IsPathFullyQualified(pointer)) throw new InvalidOperationException("当前用户目录不可用。");
    }

    private static void Erase(Dictionary<(string, string?), byte[]> set)
    {
        foreach (var value in set.Values) CryptographicOperations.ZeroMemory(value);
        set.Clear();
    }

    private static Dictionary<(string, string?), byte[]> Parse(byte[] bytes)
    {
        var result = new Dictionary<(string, string?), byte[]>();
        try
        {
            int start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            using var doc = JsonDocument.Parse(bytes.AsMemory(start), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 5 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                root.GetProperty("format").GetString() != "arena.keys.v1" ||
                !root.TryGetProperty("keys", out var entries) || entries.ValueKind != JsonValueKind.Array ||
                entries.GetArrayLength() is < 1 or > 128)
                throw new InvalidDataException("请选择 arena.keys.v1 清单，内含 1～128 条密钥。");
            int n = 0;
            foreach (var row in entries.EnumerateArray())
            {
                ++n;
                if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Any(p => p.Name is not ("endpoint" or "playerId" or "key")))
                    throw new InvalidDataException($"第 {n} 条只接受 endpoint、key 和可选的 playerId。");
                var endpoint = row.GetProperty("endpoint").GetString();
                PlayerCard.ValidateEndpoint(endpoint);
                string? id = null;
                if (row.TryGetProperty("playerId", out var player))
                {
                    id = player.GetString();
                    if (string.IsNullOrEmpty(id) || id.Length > 64 || !char.IsAsciiLetterOrDigit(id[0]) ||
                        id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
                        throw new InvalidDataException($"第 {n} 条选手 ID 无效。");
                }
                string? key = row.GetProperty("key").GetString();
                if (string.IsNullOrWhiteSpace(key) || key.Length > 4096 || key.Any(c => c is < '!' or > '~' or '"' or '{' or '}'))
                    throw new InvalidDataException($"第 {n} 条的 key 应为一行非空文本，不能含空白。");
                var binding = (endpoint!, id);
                if (result.ContainsKey(binding))
                    throw new InvalidDataException($"第 {n} 条重复。同一接口有多个账号时，请分别指定不同的 playerId。");
                result.Add(binding, Encoding.ASCII.GetBytes(key));
            }
            return result;
        }
        catch (Exception e)
        {
            Erase(result);
            if (e is InvalidDataException) throw;
            throw new InvalidDataException("密钥清单格式不正确。请检查 JSON、必填字段及重复项。");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static Dictionary<(string, string?), byte[]> FromPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Any(char.IsControl) ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请在本机选择 JSON 密钥清单。");
        try { return Parse(PlayerCards.ReadLimited(path, 512 * 1024)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException("无法读取密钥清单，请检查原文件的位置和访问权限。"); }
    }

    private void Set(Dictionary<(string, string?), byte[]> next, string? path, bool remember)
    {
        try
        {
            if (remember)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
                var tmp = pointer + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(tmp, path!, new UTF8Encoding(false));
                    File.Move(tmp, pointer, true);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            else if (File.Exists(pointer)) File.Delete(pointer);
        }
        catch
        {
            Erase(next);
            throw new IOException("无法更新清单位置，请检查个人目录权限。");
        }
        Erase(values);
        values = next;
        source = path;
        Remembered = remember;
    }

    public void SelectFile(string path, bool remember) => Set(FromPath(path), path, remember);
    public void Paste(string json)
    {
        if (json.Length > 512 * 1024) throw new InvalidDataException("清单过大，请控制在 512 KB 内。");
        Set(Parse(Encoding.UTF8.GetBytes(json)), null, false);
    }
    public void Forget()
    {
        Erase(values);
        Set(new(), null, false);
    }

    public void Restore()
    {
        if (!File.Exists(pointer)) return;
        Remembered = true;
        try
        {
            source = new UTF8Encoding(false, true).GetString(PlayerCards.ReadLimited(pointer, 65536));
            Refresh();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Erase(values);
            source = null;
        }
    }

    // Always reread a selected file before a new API game. A missing or broken source
    // invalidates its previous keys; never fall back to an older account.
    public void Refresh()
    {
        if (source == null) return;
        Erase(values);
        values = FromPath(source);
    }

    public ReadOnlyMemory<byte> For(PlayerCard card)
    {
        if (card.Adapter != "api" || card.Endpoint == null) throw new InvalidOperationException();
        if (values.TryGetValue((card.Endpoint, card.Id), out var value) || values.TryGetValue((card.Endpoint, null), out value))
            return value;
        throw new InvalidDataException($"没有匹配 {card.Name} 的密钥。请核对完整接口地址和选手 ID。");
    }

    public void Dispose() => Erase(values);
}
