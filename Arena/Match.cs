using System;
using System.Collections.Generic;

namespace Guanchao.Arena;

internal sealed record Seat(string Id, string Name, string Family, string Model);
internal sealed record Move(string Kind, string? Text = null);
internal sealed record Entry(int Round, int Seat, string Kind, string Text, int Length);

internal sealed class Match
{
    private readonly Seat[] _seats;
    private readonly HashSet<string> _families;
    private readonly List<Entry> _events = new();
    private readonly int[] _points = new int[2];
    private readonly int _starter;
    private int _next;
    private int _round = 1;
    private int _stage;
    private bool _finalOnly;
    private bool _done;
    private int _end = 20;
    private int _doubles;
    private bool _pending;
    private int _pendingSeat;

    public int Next => _next;
    public int Round => _round;
    public int Stage => _stage;
    public bool FinalOnly => _finalOnly;
    public bool Done => _done;
    public IReadOnlyList<Entry> Events => _events.AsReadOnly();
    public int[] Points => (int[])_points.Clone();

    public Match(Seat[] seats, int starter, string[] families)
    {
        if (seats == null) throw new ArgumentNullException(nameof(seats));
        if (families == null) throw new ArgumentNullException(nameof(families));
        if (seats.Length != 2) throw new ArgumentException("Need two seats.", nameof(seats));
        if (families.Length == 0) throw new ArgumentException("Need families.", nameof(families));
        if (starter != 0 && starter != 1) throw new ArgumentOutOfRangeException(nameof(starter));
        if (ReferenceEquals(seats[0], seats[1])) throw new ArgumentException("Distinct seats required.", nameof(seats));
        foreach (var s in seats)
        {
            if (s == null) throw new ArgumentException("Null seat.", nameof(seats));
            if (string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Family) || string.IsNullOrWhiteSpace(s.Model))
                throw new ArgumentException("Seat fields required.", nameof(seats));
        }
        if (string.Equals(seats[0].Id, seats[1].Id, StringComparison.Ordinal)) throw new ArgumentException("IDs must differ.", nameof(seats));
        var pool = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in families)
        {
            if (string.IsNullOrWhiteSpace(f)) throw new ArgumentException("Family required.", nameof(families));
            if (!pool.Add(f)) throw new ArgumentException("Families must be distinct.", nameof(families));
        }
        if (!pool.Contains(seats[0].Family) || !pool.Contains(seats[1].Family)) throw new ArgumentException("Seat family missing from pool.", nameof(families));
        _seats = (Seat[])seats.Clone();
        _families = pool;
        _starter = starter;
        _next = starter;
    }

    private static int Other(int seat) => seat == 0 ? 1 : 0;

    public void Play(int seat, Move move)
    {
        if (seat != 0 && seat != 1) throw new ArgumentOutOfRangeException(nameof(seat));
        if (move == null) throw new ArgumentNullException(nameof(move));
        if (_done) throw new InvalidOperationException("Match is done.");
        if (seat != _next) throw new InvalidOperationException("Out of turn.");
        string kind = move.Kind;
        if (kind != "say" && kind != "guess" && kind != "pass") throw new ArgumentException("Bad kind.", nameof(move));
        if (_finalOnly && kind == "say") throw new InvalidOperationException("Only final decisions now.");
        string? text = move.Text;
        int length = 0;
        if (kind == "say")
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Say text required.", nameof(move));
            length = CountScalars(text!);
        }
        else if (kind == "guess")
        {
            if (text == null || !_families.Contains(text)) throw new ArgumentException("Unknown family.", nameof(move));
        }
        else if (text != null)
        {
            throw new ArgumentException("Pass takes no text.", nameof(move));
        }

        if (kind == "say")
        {
            _events.Add(new Entry(_round, seat, "say", Truncate(text!, length), length));
            _next = Other(seat);
            if (_next == _starter)
            {
                if (_round == _end) _finalOnly = true;
                else _round++;
            }
            return;
        }

        _events.Add(new Entry(_round, seat, kind, text ?? string.Empty, text?.Length ?? 0));
        if (!_pending)
        {
            _pending = true;
            _pendingSeat = seat;
            _finalOnly = true;
            _next = Other(seat);
            return;
        }

        Decide(_pendingSeat, seat, kind, text);
    }

    private void Decide(int firstSeat, int secondSeat, string kind, string? text)
    {
        bool firstGuess = _events[^2].Kind == "guess";
        bool secondGuess = kind == "guess";
        bool firstCorrect = firstGuess && string.Equals(_events[^2].Text, _seats[Other(firstSeat)].Family, StringComparison.Ordinal);
        bool secondCorrect = secondGuess && string.Equals(text, _seats[Other(secondSeat)].Family, StringComparison.Ordinal);
        int gain = 10 + 5 * _stage;
        if (firstGuess || secondGuess)
        {
            if (firstGuess && secondGuess && firstCorrect && secondCorrect)
            {
                _points[firstSeat] += gain;
                _points[secondSeat] += gain - 5;
            }
            else if (firstCorrect) _points[firstSeat] += gain;
            else if (secondCorrect) _points[secondSeat] += gain;
            else if (firstGuess != secondGuess) _points[Other(firstGuess ? firstSeat : secondSeat)] += _stage == 0 ? 10 : 2;
            _pending = false;
            _done = true;
            return;
        }

        _pending = false;
        _next = _starter;
        _doubles++;
        if (_doubles <= 2)
        {
            _stage++;
            _round++;
            _end = _round + 4;
            _finalOnly = false;
        }
        else if (_doubles == 3) _finalOnly = true;
        else
        {
            _done = true;
            _points[0] -= 5;
            _points[1] -= 5;
        }
    }

    private static int CountScalars(string s)
    {
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            n++;
        }
        return n;
    }

    private static string Truncate(string s, int scalars)
    {
        if (scalars <= 300) return s;
        int cut = 300;
        int n = 0;
        int lastEnd = -1;
        for (int i = 0; i < s.Length && n < 300; i++)
        {
            char c = s[i];
            bool pair = char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
            if (pair) i++;
            n++;
            if (n >= 260 && (c == '\u3002' || c == '\uFF01' || c == '\uFF1F' || c == '.' || c == '!' || c == '?')) lastEnd = n;
        }
        if (lastEnd >= 260) cut = lastEnd;
        int taken = 0;
        int outLen = 0;
        for (int i = 0; i < s.Length && taken < cut; i++)
        {
            char c = s[i];
            bool pair = char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
            outLen += pair ? 2 : 1;
            if (pair) i++;
            taken++;
        }
        return s.Substring(0, outLen);
    }
}
