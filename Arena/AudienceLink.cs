using System.IO;
using System.Text;
using System.Text.Json;
using ArenaProtocol;
using Guanchao.Events;

namespace Guanchao.Arena;

// Local opt-in applies to new individual matches only. Never infer permission
// from an existing ledger, from a saved pair, or from an earlier generation.
internal sealed class AudienceLink(string home, string generation, string id, int sequence)
{
    static string PairFile(string home) => Path.Combine(home, ".local", "Lineup-v1.json");
    sealed record Lineup(string Generation, PlayerCard[] Cards);
    int revision = sequence, seen, stage, lastRound, end = 20;
    bool decided, guessing, pending, finished;
    ProgressPublisher? channel;

    static void Write(string path, string text)
    {
        PublicProgress.CheckPath(path);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(Encoding.UTF8.GetBytes(text));
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    internal static void Configure(string home, bool enabled)
    {
        var dir = PublicProgress.Folder(home);
        PublicProgress.CheckPath(dir);
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "enabled");
        if (!enabled) { Write(marker, "-"); return; }
        if (PublicProgress.Active(home) != "") return;
        var generation = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(PublicProgress.Folder(home, generation));
        Write(marker, generation);
    }

    internal static void Require(string home, string generation)
    {
        if (!PublicProgress.Token(generation) || PublicProgress.Active(home) != generation)
            throw new InvalidDataException("本机观战联动已关闭或已重新开启，请回到竞技场重新选择。");
    }

    internal static void SavePair(string home, string generation, CardMatch pair)
    {
        Require(home, generation);
        var loaded = ResolvePair(home, pair.Cards);
        if (loaded.Hash != pair.Hash) throw new InvalidDataException("接入已变更，请重新核对。");
        // Never serialize Selection (source path), Config (launch details), or keys.
        Write(PairFile(home), JsonSerializer.Serialize(new Lineup(generation, pair.Cards), MatchHost.Json));
        Write(Path.Combine(PublicProgress.Folder(home, generation), "lineup"), "A1");
    }

    static CardMatch ResolvePair(string home, PlayerCard[] cards)
    {
        if (cards is not [not null, not null]) throw new InvalidDataException("对阵需要两张公开选手卡。");
        return PlayerCards.Pair(PlayerCards.Resolve(new(cards[0]), home), PlayerCards.Resolve(new(cards[1]), home));
    }

    internal static PlayerCard[] LoadPair(string home, string generation)
    {
        Require(home, generation);
        if (!PublicProgress.HasLineup(home, generation)) throw new InvalidDataException("请先在竞技场保存对阵。");
        var path = PairFile(home);
        PublicProgress.CheckPath(path);
        var pair = JsonSerializer.Deserialize<Lineup>(PlayerCards.ReadLimited(path, 32768), MatchHost.Json);
        if (pair?.Generation != generation) throw new InvalidDataException("已保存的对阵不适用于本次联动。");
        var loaded = ResolvePair(home, pair.Cards);
        Require(home, generation);
        return loaded.Cards;
    }

    internal static AudienceLink? Begin(string home, Game game, bool resume = false)
    {
        try
        {
            var generation = PublicProgress.Active(home);
            if (generation == "") return null;
            // A resumption must already have been shared by this generation.
            var seq = resume ? PublicProgress.Read(home, generation, game.MatchId).Sequence : 0;
            var link = new AudienceLink(home, generation, game.MatchId, seq);
            try { link.channel=new ProgressPublisher(ProgressSubscription.Match(generation,game.MatchId)); }
            catch(Exception) { /* Read-only file signals remain available. */ }
            if(resume) link.Advance(game, null);
            link.Publish(game);
            return link;
        }
        catch (Exception) { return null; }
    }

    void Advance(Game game, Action<string>? send)
    {
        // Runner saves once per move. Never publish any part of the action itself.
        for(;seen<game.Events.Count;seen++)
        {
            var move=game.Events[seen];
            bool pair=seen>0 && game.Events[seen-1].Round==move.Round && game.Events[seen-1].Seat!=move.Seat;
            if(move.Kind!="say" && !guessing) {guessing=true;send?.Invoke("GuessStarted");}
            if(pair && lastRound!=move.Round)
            {
                lastRound=move.Round;
                send?.Invoke("RoundCompleted");
                if(move.Kind=="say" && move.Round==end && !guessing)
                { guessing=true;send?.Invoke("GuessStarted"); }
            }
            if(move.Kind=="say")continue;
            pending=!pending;
            if(!pending && move.Kind=="pass" && game.Events[seen-1].Kind=="pass")
            {
                if(stage<2)
                {
                    stage++;
                    end=move.Round+5;
                    guessing=false;
                    send?.Invoke("OvertimeStarted");
                }
                else if(game.Points==null)send?.Invoke("GuessStarted");
            }
        }
        if(!decided && game.Points!=null) {decided=true;send?.Invoke("ResultDecided");}
    }

    internal void Publish(Game game, bool final = false)
    {
        if(finished)return;
        try
        {
            if (game.MatchId != id || PublicProgress.Active(home) != generation)
            { finished=true;channel?.Dispose();return; }
            string state = !final ? "live" : game.Error == null && game.Points != null ? "done" : "stopped";
            var eventData = new PublicProgress(id, ++revision, game.Events.LastOrDefault()?.Round ?? 0,
                game.Stage, state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Write(PublicProgress.EventPath(home, generation, id), eventData.Encode());
            if(PublicProgress.Active(home)!=generation) {finished=true;channel?.Dispose();return;}
            if (final) channel?.Publish(eventData.Signal(generation,state=="done"?"MatchCompleted":"MatchInterrupted"));
            else
            {
                if(revision==1) channel?.Publish(eventData.Signal(generation,"MatchStarted"),initial:true);
                Advance(game,kind=>channel?.Publish(eventData.Signal(generation,kind)));
            }
        }
        catch (Exception) { /* An optional spectator cannot interrupt a game or its ledger. */ }
        finally { if(final) {finished=true; channel?.Finish();} }
    }
}
