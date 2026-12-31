using System.Numerics;
using System.Runtime.InteropServices;
using OneAudio;

namespace Takt;

/// <summary>
/// Changes the sample rate with a windowed sinc filter computed for the exact ratio, one row of weights for every position between two
/// samples. 48 to 16 kHz needs a single row, 44.1 to 16 kHz needs 160.
/// </summary>
internal sealed class Resampler
{
    private const int Lobes = 40;            // on each side; more makes the slope at the top of the band steeper
    private const double Pass = 0.95;        // where in the band the slope is half way down
    private const double Beta = 9;           // Kaiser window: what does not belong ends about 90 dB down
    private const int LargestTable = 2 << 20;

    private readonly int _channels, _up, _down, _taps, _stride;
    private readonly float[] _weights = [];
    private readonly float[][] _held = [];   // for each channel the samples the filter still needs
    private readonly IResampler? _other;     // for rates so odd that the table would be huge
    private float[] _ready = [];
    private int _filled, _at, _phase;
    private long _taken, _given;

    public Resampler(int from, int to, int channels)
    {
        _channels = channels;
        var common = (int)BigInteger.GreatestCommonDivisor(from, to);
        (_up, _down) = (to / common, from / common);
        var scale = Math.Min(1.0, (double)to / from);
        _taps = 2 * (int)Math.Ceiling(Lobes / scale);
        _stride = (_taps + Vector<float>.Count - 1) / Vector<float>.Count * Vector<float>.Count;
        if ((long)_up * _stride > LargestTable) { _other = Codecs.Resampler(from, to, channels); return; }
        _weights = Weights(_up, _taps, _stride, scale * Pass);
        _held = [.. Enumerable.Range(0, channels).Select(_ => new float[_stride * 2 + 8192])];
        _filled = _taps / 2 - 1; // silence before the first sample, so that nothing is delayed
    }

    /// <summary>Takes interleaved samples and returns what is ready. The answer is valid until the next call.</summary>
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input)
    {
        if (_other is not null) return ProcessOther(input);
        var frames = input.Length / _channels;
        _taken += frames;
        return Run(input, frames, long.MaxValue);
    }

    /// <summary>The rest, as if silence followed.</summary>
    public ReadOnlySpan<float> Flush()
    {
        if (_other is not null)
        {
            Reserve(_other.MaxOutputFrames(65_536));
            return _ready.AsSpan(0, _other.Flush(_ready) * _channels);
        }
        var due = (_taken * _up + _down - 1) / _down;
        return Run(default, _taps / 2 + 1, due - _given);
    }

    private ReadOnlySpan<float> Run(ReadOnlySpan<float> input, int frames, long most)
    {
        for (var c = 0; c < _channels; c++)
        {
            // The filter reads whole vectors, a little past its last weight, where the weights are zero.
            if (_held[c].Length < _filled + frames + _stride) Array.Resize(ref _held[c], (_filled + frames + _stride) * 2);
            var place = _held[c].AsSpan(_filled, frames);
            if (input.IsEmpty) place.Clear();
            else if (_channels == 1) input[..frames].CopyTo(place);
            else for (var i = 0; i < frames; i++) place[i] = input[i * _channels + c];
        }
        _filled += frames;
        Reserve((int)((long)frames * _up / _down) + 2);
        var made = 0;
        for (; _at + _taps <= _filled && made < most; made++)
        {
            var weights = _weights.AsSpan(_phase * _stride, _stride);
            for (var c = 0; c < _channels; c++) _ready[made * _channels + c] = Sum(_held[c].AsSpan(_at, _stride), weights);
            _phase += _down;
            _at += _phase / _up;
            _phase %= _up;
        }
        _given += made;
        var used = Math.Min(_at, _filled);
        foreach (var held in _held) held.AsSpan(used, _filled - used).CopyTo(held);
        (_filled, _at) = (_filled - used, _at - used);
        return _ready.AsSpan(0, made * _channels);
    }

    private static float Sum(ReadOnlySpan<float> samples, ReadOnlySpan<float> weights)
    {
        var a = MemoryMarshal.Cast<float, Vector<float>>(samples);
        var b = MemoryMarshal.Cast<float, Vector<float>>(weights)[..a.Length];
        Vector<float> one = default, two = default, three = default, four = default;
        var i = 0;
        for (; i + 3 < a.Length && i + 3 < b.Length; i += 4)
        {
            one = Vector.MultiplyAddEstimate(a[i], b[i], one);
            two = Vector.MultiplyAddEstimate(a[i + 1], b[i + 1], two);
            three = Vector.MultiplyAddEstimate(a[i + 2], b[i + 2], three);
            four = Vector.MultiplyAddEstimate(a[i + 3], b[i + 3], four);
        }
        for (; i < a.Length; i++) one = Vector.MultiplyAddEstimate(a[i], b[i], one);
        return Vector.Sum(one + two + (three + four));
    }

    private ReadOnlySpan<float> ProcessOther(ReadOnlySpan<float> input)
    {
        Reserve(_other!.MaxOutputFrames(input.Length / _channels) + 16);
        var made = 0;
        while (!input.IsEmpty)
        {
            _other.Process(input, _ready.AsSpan(made * _channels), out var used, out var written);
            made += written;
            if (used == 0 && written == 0) break;
            input = input[(used * _channels)..];
        }
        return _ready.AsSpan(0, made * _channels);
    }

    private void Reserve(int frames)
    {
        if (_ready.Length < frames * _channels) _ready = new float[frames * _channels * 2]; // pieces of the same length may give a sample more or less
    }

    private static float[] Weights(int phases, int taps, int stride, double band)
    {
        var table = new float[phases * stride];
        var row = new double[taps];
        var half = taps / 2;
        for (var phase = 0; phase < phases; phase++)
        {
            double sum = 0;
            for (var i = 0; i < taps; i++)
            {
                var x = i - (half - 1) - (double)phase / phases;
                var edge = x / half;
                var sinc = x == 0 ? 1 : Math.Sin(Math.PI * band * x) / (Math.PI * band * x);
                sum += row[i] = Math.Abs(edge) >= 1 ? 0 : sinc * Bessel(Beta * Math.Sqrt(1 - edge * edge));
            }
            for (var i = 0; i < taps; i++) table[phase * stride + i] = (float)(row[i] / sum);
        }
        return table;
    }

    /// <summary>The modified Bessel function of order zero, as a series.</summary>
    private static double Bessel(double x)
    {
        double sum = 1, term = 1;
        for (var k = 1; term > sum * 1e-12; k++) sum += term *= x / (2 * k) * (x / (2 * k));
        return sum;
    }
}
