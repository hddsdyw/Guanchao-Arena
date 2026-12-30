using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

internal static class PlayerChecks
{
    private static void Require(bool yes, string area)
    {
        if (!yes) throw new InvalidOperationException(area);
    }

    private static void Reject(Action action, string area)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException) { return; }
        throw new InvalidOperationException("expected rejection: " + area);
    }

    private sealed class MockApi(string marker) : HttpMessageHandler
    {
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ++Calls;
            string payload = await request.Content!.ReadAsStringAsync(token);
            Require(request.RequestUri!.Host == "one.invalid" && request.Method == HttpMethod.Post &&
                request.Headers.Authorization?.Parameter == marker && !payload.Contains(marker) && !payload.Contains("tools"),
                "mock destination, no key inside prompt");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"{\"number\":34}"}}],"usage":{"prompt_tokens":11,"completion_tokens":5}}""")
            };
        }
    }

    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("arena-cards-");
        try
        {
            CheckFiles(dir.FullName);
            CheckHistory(dir.FullName);
        }
        finally { dir.Delete(true); }
    }

    private static void CheckFiles(string root)
    {
        string file = Path.Combine(root, "a.player.json");
        string keyFile = Path.Combine(root, "external-keys.json");
        string pointer = Path.Combine(root, "per-user", "path.txt");
        const string endpoint = "https://one.invalid/v1/chat/completions";
        var api = new PlayerCard(PlayerCard.Version, "frost", "霜", "GPT", "model-v1", "api", endpoint);
        var other = api with { Id = "rain", Name = "雨" };
        string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
        string Public(PlayerCard c) => JsonSerializer.Serialize(c, MatchHost.Json);
        string KeyList(string a) => JsonSerializer.Serialize(new
        {
            format = "arena.keys.v1",
            keys = new object[] { new { endpoint, key = a }, new { endpoint, key = second, playerId = "rain" } }
        });
        void Card(string text) => File.WriteAllText(file, text);
        Card(Public(api));
        var selection = PlayerCards.Read(file);
        var x = PlayerCards.Resolve(selection, PlayerCards.Home);
        var y = PlayerCards.Resolve(new Selection(other), PlayerCards.Home);
        var plan = PlayerCards.Pair(x, y);
        Require(plan.Config.Seats[0].Id == "frost" && plan.Config.Seats[1].Model == "model-v1", "same model with independent IDs");
        Require(PlayerCards.Pair(y, x).Hash != plan.Hash, "frozen seat order");
        Reject(() => PlayerCards.Pair(x, x), "duplicate id");
        foreach (var bad in new[] { "{}", """{"seats":[],"players":[]}""", Public(api) + "[]", new string('a', 16385),
            Public(api)[..^1] + ",\"id\":\"other\"}", Public(api)[..^1] + ",\"key\":\"private\"}",
            Public(api)[..^1] + ",\"exe\":\"bad.exe\"}", Public(api)[..^1] + ",\"memory\":\"private\"}",
            Public(api with { Endpoint = "https://one.invalid/chat/completions?token=x" }),
            Public(api with { Endpoint = "http://one.invalid/chat/completions" }),
            Public(api with { Endpoint = "https://x@one.invalid/chat/completions" }) })
        {
            Card(bad);
            Reject(() => PlayerCards.Read(file), "untrusted JSON");
        }
        Card(Public(other));
        Reject(() => PlayerCards.Resolve(selection, PlayerCards.Home), "changed after preview");
        var missing = new Selection(api with { Adapter = "external", Endpoint = null });
        Reject(() => PlayerCards.Resolve(missing, root), "missing provider");
        Require(!Directory.Exists(Path.Combine(root, ".local")), "no side effects from preview");
        string local = Directory.CreateDirectory(Path.Combine(root, ".local")).FullName;
        var binding = new LocalBinding(missing.Card.Id, missing.Card.Family, missing.Card.Model,
            "external", Path.Combine(PlayerCards.Home, "Guanchao.Arena.exe"), ["--offline"], ["--inspect"]);
        File.WriteAllText(Path.Combine(local, "PlayerConnections.json"), JsonSerializer.Serialize(new[] { binding }, MatchHost.Json));
        Require(PlayerCards.Resolve(missing, root).History?.Args is ["--inspect"], "local registration preview");
        Reject(() => PlayerCards.Resolve(new Selection(missing.Card with { Model = "upgraded" }), root), "registered model conflict");
        Require(!Directory.Exists(Path.Combine(local, "Matches")), "no dispatch on import");
        using (var keys = new KeyRing(pointer))
        {
            keys.Paste(KeyList(first));
            Require(keys.Count == 2 && !File.Exists(pointer), "paste is volatile");
            Reject(() => keys.Paste("""{"format":"arena.keys.v1","keys":[]}"""), "empty batch");
            Reject(() => keys.Paste(KeyList(first).Replace(",\"playerId\":\"rain\"", "")), "duplicate destination");
            Require(Encoding.ASCII.GetString(keys.For(api).Span) == first &&
                Encoding.ASCII.GetString(keys.For(other).Span) == second, "exact endpoint and per-player precedence");
            Reject(() => keys.For(api with { Endpoint = "https://one.invalid/v2/chat/completions" }), "different path");
            Reject(() => keys.For(api with { Endpoint = "https://two.invalid/v1/chat/completions" }), "different host");
            Require(!JsonSerializer.Serialize(plan).Contains(first) && !plan.ConfirmText().Contains(first), "no credentials in plan");
            File.WriteAllText(keyFile, KeyList(first));
            var dialog = new KeysWindow(keys);
            Require(dialog.RememberLocation.IsChecked == true && !File.Exists(pointer), "default checked, opening saves nothing");
            dialog.LoadFile(keyFile);
            Require(keys.Remembered && File.ReadAllText(pointer) == keyFile, "file remembers path by default");
            dialog.RememberLocation.IsChecked = false;
            dialog.LoadFile(keyFile);
            Require(!keys.Remembered && keys.Count == 2 && !File.Exists(pointer), "temporary file clears previous path");
            dialog.Close();
            var reopened = new KeysWindow(keys);
            Require(reopened.RememberLocation.IsChecked == true && !File.Exists(pointer), "new dialog defaults to remembering the next file only");
            reopened.LoadFile(keyFile);
            keys.Paste(KeyList(first));
            Require(!keys.Remembered && !File.Exists(pointer) && !keys.FromFile, "paste never remembers");
            reopened.LoadFile(keyFile);
            reopened.Close();
        }
        Require(File.ReadAllText(pointer) == keyFile, "only path remembered");
        using (var keys = new KeyRing(pointer))
        {
            keys.Restore();
            Require(keys.Count == 2 && keys.Remembered, "reopen");
            File.WriteAllText(keyFile, KeyList("rotated"));
            keys.Refresh();
            Require(Encoding.ASCII.GetString(keys.For(api).Span) == "rotated", "rotation");
            File.Move(keyFile, keyFile + ".moved");
            Reject(() => keys.Refresh(), "missing source");
            Require(keys.Count == 0, "old keys unavailable");
            File.Move(keyFile + ".moved", keyFile);
            keys.Refresh();
            keys.Forget();
            Require(!File.Exists(pointer) && File.Exists(keyFile) && keys.Count == 0, "forget respects original");
            Reject(() => plan.Play(keys, null, default, Path.Combine(root, "never")).GetAwaiter().GetResult(), "preflight");
            Require(!Directory.Exists(Path.Combine(root, "never")), "missing key never starts either player");
        }
        var transport = new MockApi(first);
        using var http = new HttpClient(transport);
        var answer = Task.Run(() => BuiltinPlayer.ApiTurn(http, api, first, "test")).GetAwaiter().GetResult();
        Require(transport.Calls == 1 && answer is ("{\"number\":34}", 11, 5), "one mock request with usage");
    }

    private static void CheckHistory(string root)
    {
        const string family = "GPT", id = "first", model = "model-v1";
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        using (var player = new SeatMemory(root, first, family, id, model))
        {
            Require(player.Before.Text == "", "empty");
            Require(player.Publish("私人复盘", "最初\n完整原文"), "initial");
            Require(!player.Publish("重复", "不能写入"), "review idempotency");
            Require(player.Publish("补充", "最初\n完整原文😀", "add"), "append");
            Require(player.Publish("修订", "最初\n修改原文", "edit"), "revise");
        }
        Reject(() => new SeatMemory(root, first, family, id, model).Dispose(), "no repeated review after restart");
        using (var player = new SeatMemory(root, second, family, id, model))
        {
            Require(player.Before.Text == "最初\n修改原文", "restart");
            player.Publish("删减", "最初");
            player.Publish("清空", "", "clear");
        }
        var list = SeatMemory.History(root, family, id, model);
        Require(list.Count == 5 && list[4].Before.Text == "" && list[3].Before.Text == "最初\n完整原文" &&
            list[2].Before.Text.EndsWith("😀") && list[1].Before == list[2].After &&
            list[0].After.Text == "" && list[0].Review == "清空" && list[0].MatchId == second, "full chain");
        Reject(() => SeatMemory.History(root, family, "other", model), "owner binding");
        Reject(() => SeatMemory.History(root, family, id, "changed"), "model binding");
        Reject(() => SeatMemory.History(root, family, id, model, "other"), "project binding");
        string mem = Path.Combine(root, "Memory", family);
        string file = Path.Combine(mem, "current.json");
        var prior = File.ReadAllBytes(file);
        using (var player = new SeatMemory(root, Guid.NewGuid().ToString("N"), family, id, model))
        {
            var path = SeatMemory.VersionPath(mem, 6);
            Directory.CreateDirectory(path);
            Reject(() => player.Publish("失败", "不能覆盖"), "archive unavailable");
            Require(File.ReadAllBytes(file).SequenceEqual(prior), "no overwrite when backup fails");
            Directory.Delete(path);
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => player.Publish("写到一半", "未提交"), "current locked");
            Require(SeatMemory.History(root, family, id, model).Count == 5, "pending is not committed");
            player.Publish("恢复", "确实提交");
            Require(SeatMemory.History(root, family, id, model).Count == 6, "one commit after interruption");
        }
    }
}
