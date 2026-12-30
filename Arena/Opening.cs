using System.Security.Cryptography;

namespace Guanchao.Arena;

internal enum Guess { GreaterOrEqual, LessOrEqual, Range }

internal sealed class Opening
{
    readonly int number;
    readonly int draw;
    bool settled;

    Opening(int number, int draw) => (this.number, this.draw) = (number, draw);

    public static Opening Seal(int number)
    {
        if (number is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(number));
        return new Opening(number, RandomNumberGenerator.GetInt32(number + 1));
    }

    public (int Number, int Draw, bool BFirst) Decide(Guess guess, int lower = 0)
    {
        if (settled) throw new InvalidOperationException("本局已经揭晓");
        bool hit = guess switch
        {
            Guess.GreaterOrEqual => 2 * draw >= number,
            Guess.LessOrEqual => 2 * draw <= number,
            Guess.Range when lower is >= 0 and <= 56 => lower <= number && number <= lower + 44,
            _ => throw new ArgumentOutOfRangeException()
        };
        settled = true;
        return (number, draw, hit);
    }

    internal static void Check()
    {
        for (int a = 0; a <= 100; a++)
        {
            for (int x = 0; x <= a; x++)
            {
                if (new Opening(a,x).Decide(Guess.GreaterOrEqual).BFirst != (x >= a / 2.0) ||
                    new Opening(a,x).Decide(Guess.LessOrEqual).BFirst != (x <= a / 2.0))
                    throw new InvalidOperationException();
            }
            for (int l = 0; l <= 56; l++)
                if (new Opening(a,0).Decide(Guess.Range,l).BFirst != Enumerable.Range(l,45).Contains(a))
                    throw new InvalidOperationException();
        }
        var round = Seal(0);
        try { round.Decide(Guess.Range,57); throw new Exception(); }
        catch (ArgumentOutOfRangeException) { }
        round.Decide(Guess.Range);
        try { round.Decide(Guess.LessOrEqual); throw new Exception(); }
        catch (InvalidOperationException) { }
    }
}
