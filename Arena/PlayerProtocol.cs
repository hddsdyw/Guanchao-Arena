using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guanchao.Arena;

internal static class PlayerProtocol
{
    const string Version = "arena.opening.v1";
    static readonly UTF8Encoding Utf8 = new(false, true);

    static void RequireFields(JsonElement obj, params string[] expected)
    {
        var fields = obj.EnumerateObject().Select(p => p.Name).ToArray();
        if (fields.Length != expected.Length || !expected.All(fields.Contains))
            throw new InvalidDataException();
    }

    // One private process per participant. Never relay another player's output.
    static async Task<JsonElement> Ask(JsonElement player, string matchId, string action)
    {
        RequireFields(player, "exe", "args");
        var exe = player.GetProperty("exe").GetString()!;
        if (!Path.IsPathFullyQualified(exe) || !File.Exists(exe) ||
            !string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8,
            WorkingDirectory = Path.GetTempPath()
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(key) is string value) info.Environment[key] = value;
        foreach (var arg in player.GetProperty("args").EnumerateArray())
            info.ArgumentList.Add(arg.GetString()!);
        var requestId = Guid.NewGuid().ToString("N");
        var line = JsonSerializer.Serialize(new { protocol = Version, matchId, requestId, action });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var child = Process.Start(info) ?? throw new InvalidOperationException();
        try
        {
            var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await child.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            child.StandardInput.Close();
            var bytes = new byte[4097];
            int length = 0;
            while (true)
            {
                int n = await child.StandardOutput.BaseStream.ReadAsync(bytes.AsMemory(length), ct);
                if (n == 0) break;
                length += n;
                if (length > 4096) throw new InvalidDataException();
            }
            await child.WaitForExitAsync(ct);
            await drain;
            string reply = Utf8.GetString(bytes, 0, length);
            if (child.ExitCode != 0 || !reply.EndsWith('\n') ||
                reply[..^1].TrimEnd('\r').IndexOfAny(['\r','\n']) >= 0)
                throw new InvalidDataException();
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            RequireFields(root, "protocol", "requestId", "decision");
            if (root.GetProperty("protocol").GetString() != Version ||
                root.GetProperty("requestId").GetString() != requestId)
                throw new InvalidDataException();
            return root.GetProperty("decision").Clone();
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    internal static async Task<int> Run(string path)
    {
        var matchId = Guid.NewGuid().ToString("N");
        var stage = "config";
        try
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var players = config.RootElement;
            RequireFields(players, "first", "second");
            bool swap = RandomNumberGenerator.GetInt32(2) == 1;
            var a = swap ? "second" : "first";
            var b = swap ? "first" : "second";
            stage = "seal";
            var seal = await Ask(players.GetProperty(a), matchId, stage);
            RequireFields(seal, "number");
            var opening = Opening.Seal(seal.GetProperty("number").GetInt32());
            stage = "guess";
            var bet = await Ask(players.GetProperty(b), matchId, stage);
            var kind = bet.GetProperty("kind").GetString();
            var choice = kind switch
            {
                "ge" => Guess.GreaterOrEqual, "le" => Guess.LessOrEqual,
                "range" => Guess.Range, _ => throw new InvalidDataException()
            };
            if (choice == Guess.Range) RequireFields(bet, "kind", "lower");
            else RequireFields(bet, "kind");
            var result = opening.Decide(choice, choice == Guess.Range ? bet.GetProperty("lower").GetInt32() : 0);
            Console.WriteLine(JsonSerializer.Serialize(new { protocol = Version, matchId, a, b,
                number = result.Number, x = result.Draw, decision = bet, starter = result.BFirst ? b : a }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { matchId, stage, error = ex.GetType().Name }));
            return 1;
        }
    }
}
