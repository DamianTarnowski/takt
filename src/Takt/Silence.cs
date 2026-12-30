using System.Runtime.InteropServices;

namespace Takt;

/// <summary>Finds the silence before the first sound and after the last one.</summary>
internal sealed class Silence(int rate, int channels)
{
    private const double Margin = 0.25; // seconds left on both sides: the "f" or "s" that begins a word is as quiet as the room

    private readonly int _step = rate / 100;
    private readonly List<float> _power = []; // for every 10 ms
    private double _sum;
    private int _count;

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            _sum += sample * (double)sample;
            if (++_count < _step * channels) continue;
            _power.Add((float)(_sum / _count));
            (_sum, _count) = (0, 0);
        }
    }

    /// <summary>
    /// Where the recording should begin and end, in seconds. People are recorded at levels that differ by 30 dB and more, so what counts as
    /// silence is judged against the loud and the quiet moments of the same recording. When the two are close, there is no silence to
    /// speak of, or there is nothing but silence, and the recording stays as it is.
    /// </summary>
    public (double From, double To) Around()
    {
        if (_power.Count < 60) return (0, double.MaxValue);
        // In every tenth of a second the average, and the fifth loudest of its ten steps: a click of up to 30 ms lies in four of them at most
        // and must not make quiet speech look like silence, while the shortest "yes" fills more.
        var ordered = new double[_power.Count / 10];
        var most = 0f;
        Span<float> steps = stackalloc float[10];
        for (var i = 0; i < ordered.Length; i++)
        {
            CollectionsMarshal.AsSpan(_power).Slice(i * 10, 10).CopyTo(steps);
            foreach (var power in steps) ordered[i] += power / 10.0;
            steps.Sort();
            most = Math.Max(most, steps[^5]);
        }
        Array.Sort(ordered);
        // Nearly the quietest tenth of a second: with a larger share, quiet speech would pass for the room in a recording with little silence.
        double room = Level.Of(ordered[ordered.Length / 50]), loud = Level.Of(most);
        // 9 dB over the room or 50 dB under the loud moments, whichever is higher, but never closer to them than 25 dB. In a noisy place
        // that last rule wins, the noise counts as sound and nothing is cut, which is the safe mistake.
        var limit = Math.Pow(10, Math.Min(Math.Max(room + 9, loud - 50), loud - 25) / 10);
        int first = 0, last = _power.Count - 1;
        while (first < _power.Count && !Sounds(first, 1)) first++;
        if (first == _power.Count) return (0, double.MaxValue);
        while (last > first && !Sounds(last, -1)) last--;
        var step = _step / (double)rate;
        return (Math.Max(0, first * step - Margin), last == _power.Count - 1 ? double.MaxValue : (last + 1) * step + Margin);

        // Three of five in a row, so that the click of a button is not taken for speech.
        bool Sounds(int at, int direction)
        {
            var sounding = 0;
            for (var i = 0; i < 5; i++)
                if (at + i * direction is var place && place >= 0 && place < _power.Count && _power[place] > limit) sounding++;
            return _power[at] > limit && sounding >= 3;
        }
    }
}
