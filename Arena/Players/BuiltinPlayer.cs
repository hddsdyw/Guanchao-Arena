using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

// This endpoint has its own process per player per match. It returns public actions
// and a review acknowledgement only. No prompt, secret or private file reaches the host.
internal static class BuiltinPlayer
{
    internal const string Project = "arena.local.v1";
    internal static string Root(PlayerCard card)
    {
        var scope = JsonSerializer.SerializeToUtf8Bytes(new[] { Project, card.Id, card.Family, card.Model, card.Adapter, card.Endpoint });
        return Path.Combine(AppContext.BaseDirectory, ".local", "PlayerData", Convert.ToHexString(SHA256.HashData(scope)));
    }

    internal static int ShowHistory(string packed)
    {
        var card = PlayerCards.Parse(packed);
        if (card.Adapter is not ("offline" or "api")) return 2;
        return HistoryWindow.Open(Root(card), card.Family, card.Id, card.Model, Project);
    }

    internal static async Task<int> Run(string packed)
    {
        SeatMemory? memory = null;
        string? key = null;
        try
        {
            var card = PlayerCards.Parse(packed);
            if (card.Adapter is not ("offline" or "api") || !Console.IsInputRedirected || !Console.IsOutputRedirected)
                return 2;
            Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false, true);
            if (!card.IsDemo())
            {
                // A separate, one-time stdin line from the launcher, not an arena event.
                string? first = Console.ReadLine();
                if (first == null || !first.StartsWith("KEY ", StringComparison.Ordinal) || first.Length is < 5 or > 4100) return 2;
                key = first[4..];
            }
            using var http = card.IsDemo() ? null : new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
            }) { Timeout = TimeSpan.FromSeconds(53), MaxResponseContentBufferSize = 512 * 1024 };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? current = null;
            string phase = "opening";
            int seat = -1;
            while (Console.ReadLine() is string line)
            {
                var frame = JsonSerializer.Deserialize<JsonElement>(line, SeatMemory.Json);
                string match = MatchText.Field(frame, "matchId");
                string requestId = MatchText.Field(frame, "requestId");
                string action = MatchText.Field(frame, "action");
                var data = frame.GetProperty("data");
                if (MatchText.Field(frame, "protocol") != Participant.Version ||
                    !Guid.TryParseExact(requestId, "N", out _) || !seen.Add(requestId) || seen.Count > 37 ||
                    (current ??= match) != match || !(phase switch
                    {
                        "opening" => action is "seal" or "guess",
                        "play" => action is "turn" or "note",
                        "review" => action == "review",
                        _ => false
                    })) return 1;
                memory ??= new SeatMemory(Root(card), match, card.Family, card.Id, card.Model, Project);
                if (action is "turn" or "note" or "review")
                {
                    var received = data.GetProperty("seat").GetInt32();
                    if (received is not (0 or 1) || seat >= 0 && seat != received) return 1;
                    seat = received;
                }
                if (action is "note" or "review")
                {
                    var me = data.GetProperty("seats")[seat];
                    if (MatchText.Field(data, "matchId") != match || MatchText.Field(me, "id") != card.Id ||
                        MatchText.Field(me, "family") != card.Family || MatchText.Field(me, "model") != card.Model)
                        return 1;
                }
                string raw;
                if (card.IsDemo()) raw = Demo(card, seat, action, data, memory.Before);
                else
                {
                    // Each request is self-contained. Never include another match's transcript or any prior note.
                    var prompt = MatchText.Prompt(action, data, seat, memory.Before.Text);
                    var response = await ApiTurn(http!, card, key!, prompt);
                    raw = response.Content;
                    memory.Log(new { at = DateTimeOffset.UtcNow, action, n = seen.Count, response.Input, response.Output });
                }
                var decision = MatchText.Decision(raw, action, data);
                if (key != null && decision.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.String &&
                    p.Value.GetString()!.Contains(key, StringComparison.Ordinal))) return 1;
                if (action == "review")
                {
                    memory.Publish(MatchText.Field(decision, "review"), MatchText.Field(decision, "memory"));
                    decision = JsonSerializer.SerializeToElement(new { ok = true });
                }
                string output = JsonSerializer.Serialize(new { protocol = Participant.Version, requestId, decision }, SeatMemory.Json);
                if (Encoding.UTF8.GetByteCount(output) > 8192) return 1;
                Console.WriteLine(output);
                Console.Out.Flush();
                if (action == "review") return 0;
                phase = action == "note" ? "review" : "play";
            }
            return 0;
        }
        catch (Exception) { return 1; } // Never write a response body, endpoint exception or key to a log.
        finally { memory?.Dispose(); }
    }

    internal static async Task<(string Content, long? Input, long? Output)> ApiTurn(HttpClient http, PlayerCard card, string key, string prompt)
    {
        card.Validate();
        if (card.Adapter != "api" || key.Length == 0) throw new InvalidDataException();
        using var request = new HttpRequestMessage(HttpMethod.Post, card.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model = card.Model,
            messages = new[] { new { role = "user", content = prompt } },
            stream = false
        }, SeatMemory.Json), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var root = doc.RootElement;
        var choice = root.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() != "stop") throw new InvalidDataException();
        string answer = MatchText.Field(choice.GetProperty("message"), "content");
        if (answer.Contains(key, StringComparison.Ordinal)) throw new InvalidDataException();
        long? Count(string name) => root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var total) && total >= 0 ? total : null;
        return (answer, Count("prompt_tokens"), Count("completion_tokens"));
    }

    private static string Demo(PlayerCard card, int seat, string action, JsonElement data, MemoryState before)
    {
        object Decision()
        {
            switch (action)
            {
                case "seal": return new { number = 74 };
                case "guess": return new { kind = "range", lower = 40 };
                case "turn":
                    if (data.GetProperty("finalOnly").GetBoolean()) return new { kind = "pass" };
                    int round = data.GetProperty("round").GetInt32();
                    bool first = data.GetProperty("opening").GetProperty("starter").GetInt32() == seat;
                    if (round == 1) return new { kind = "say", text = first ? "如果只用一种声音描述清晨，你会选什么？" : "第一班渡船的汽笛。听见它，就知道天快亮了。" };
                    if (round == 2) return new { kind = "say", text = first ? "把这个画面缩成六个字试试。" : "一声笛，半江红。" };
                    return new { kind = "guess", text = card.Family == "GPT" ? "Gemini" : "GPT" };
                case "note": return new { text = "谢谢你，一起等到了天亮。" };
                case "review":
                    var points = data.GetProperty("points")[seat].GetInt32() / 10m;
                    string next = $"第 {before.Version + 1} 次练习。尝试从短句和格式限制的执行方式辨别对手。";
                    return new { review = $"本场获得 {points:0.#} 分。在第 3 轮给出猜测。", memory = next };
                default: throw new InvalidDataException();
            }
        }
        return JsonSerializer.Serialize(Decision(), SeatMemory.Json);
    }
}
