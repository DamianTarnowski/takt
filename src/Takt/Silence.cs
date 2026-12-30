using System.Buffers.Binary;

namespace Takt;

/// <summary>Finds the silence before the first sound and after the last one.</summary>
internal static class Silence
{
    public const double Margin = 0.25; // seconds left on both sides: the "f" or "s" that begins a word is as quiet as the room

    /// <summary>
    /// Where the recording should begin and end, in frames. People are recorded at levels that differ by 30 dB and more, so what counts as
    /// silence is judged against the loudest and the quietest moments of the same recording. When the two are close, there is no silence
    /// to speak of, or there is nothing but silence, and the recording stays as it is.
    /// </summary>
    public static (int From, int To) Around(ReadOnlySpan<byte> pcm, int channels, int rate)
    {
        var frames = pcm.Length / 2 / channels;
        var step = rate / 100;
        var power = new double[frames / step]; // for every 10 ms
        for (var i = 0; i < power.Length; i++)
        {
            var part = pcm.Slice(i * step * channels * 2, step * channels * 2);
            for (var at = 0; at < part.Length; at += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(part[at..]) / 32768.0;
                power[i] += sample * sample;
            }
            power[i] /= step * channels;
        }
        if (power.Length < 20) return (0, frames);
        var ordered = new double[power.Length / 10];
        for (var i = 0; i < ordered.Length; i++) ordered[i] = power.AsSpan(i * 10, 10).ToArray().Average();
        Array.Sort(ordered);
        // Nearly the quietest moment. With a larger share, quiet speech would pass for the room in a recording with little silence.
        double room = Level.Of(ordered[ordered.Length / 50]), loudest = Level.Of(ordered[^1]);
        // 9 dB over the room or 40 dB under the loudest, whichever is higher, but never closer to the loudest than 25 dB. In a noisy
        // place that last rule wins, the noise counts as sound and nothing is cut, which is the safe mistake.
        var limit = Math.Pow(10, Math.Min(Math.Max(room + 9, loudest - 40), loudest - 25) / 10);
        int first = 0, last = power.Length - 1;
        while (first < power.Length && !Sounds(first, 1)) first++;
        if (first == power.Length) return (0, frames);
        while (last > first && !Sounds(last, -1)) last--;
        var margin = (int)(Margin * rate);
        return (Math.Max(0, first * step - margin), last == power.Length - 1 ? frames : Math.Min(frames, (last + 1) * step + margin));

        // Three of five in a row, so that the click of a button is not taken for speech.
        bool Sounds(int at, int direction)
        {
            var loud = 0;
            for (var i = 0; i < 5; i++)
                if (at + i * direction is var place && place >= 0 && place < power.Length && power[place] > limit) loud++;
            return power[at] > limit && loud >= 3;
        }
    }
}
