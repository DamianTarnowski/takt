using System.Buffers.Binary;

namespace Takt;

/// <summary>
/// Changes the sample rate of live sound that comes in small pieces, as voice assistants need it: 48 kHz from a browser to the 16 or
/// 24 kHz of a speech model and back. Input and output are 16-bit little-endian PCM without a header. One object serves one direction
/// of one conversation and is not safe to use from several threads at once.
/// </summary>
/// <remarks>
/// The sound comes out a little later than it went in, because the filter has to look 40 samples of the lower rate ahead: 5 ms at 8 kHz,
/// 2.5 ms at 16 kHz, 1.7 ms at 24 kHz. After the first pieces nothing is allocated, unless a piece is longer than all before it. Neither
/// is promised for rates with hardly any common divisor, for example 44,100 and 48,001.
/// </remarks>
public sealed class PcmResampler
{
    private const int Block = 4096; // frames at once

    private readonly int _channels;
    private readonly Resampler? _resampler;
    private readonly byte[] _cut = new byte[4]; // the beginning of a frame whose rest is in the next piece
    private readonly float[] _input;
    private byte[] _output = [];
    private int _cutBytes, _filled;
    private bool _finished;

    /// <param name="fromRate">Samples a second that come in, from 8,000 to 192,000.</param>
    /// <param name="toRate">Samples a second that should come out, from 8,000 to 192,000.</param>
    /// <param name="channels">1 for mono, 2 for interleaved stereo.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value outside these ranges.</exception>
    public PcmResampler(int fromRate, int toRate, int channels = 1)
    {
        foreach (var (rate, name) in ((int, string)[])[(fromRate, nameof(fromRate)), (toRate, nameof(toRate))])
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(rate, 8_000, name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(rate, 192_000, name);
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, 2);
        _channels = channels;
        _input = new float[Block * channels];
        _resampler = fromRate == toRate ? null : new Resampler(fromRate, toRate, channels);
    }

    /// <summary>
    /// Level of the last piece in decibels below full scale, −120 for silence. Enough for a microphone meter, and to notice that somebody
    /// started to speak.
    /// </summary>
    public double LevelDb { get; private set; } = -120;

    /// <summary>
    /// Takes a piece, also one that ends in the middle of a sample, and returns what is ready. The rest of that sample has to come with the
    /// next piece.
    /// </summary>
    /// <returns>Sound that is valid until the next call. Empty when the piece was too short to give any.</returns>
    /// <exception cref="InvalidOperationException">After <see cref="Finish"/>.</exception>
    public ReadOnlySpan<byte> Process(ReadOnlySpan<byte> pcm)
    {
        Begin();
        var frame = 2 * _channels;
        double sum = 0;
        long count = 0;
        if (_cutBytes > 0)
        {
            var missing = Math.Min(frame - _cutBytes, pcm.Length);
            pcm[..missing].CopyTo(_cut.AsSpan(_cutBytes));
            _cutBytes += missing;
            pcm = pcm[missing..];
            if (_cutBytes == frame) Take(_cut.AsSpan(0, frame), ref sum, ref count);
            else return Ready(sum, count);
        }
        _cutBytes = pcm.Length % frame;
        pcm[^_cutBytes..].CopyTo(_cut);
        pcm = pcm[..^_cutBytes];
        while (!pcm.IsEmpty)
        {
            var now = pcm[..Math.Min(pcm.Length, Block * frame)];
            Take(now, ref sum, ref count);
            pcm = pcm[now.Length..];
        }
        return Ready(sum, count);
    }

    /// <summary>The same for samples between −1 and 1, as an AudioWorklet of a browser gives them.</summary>
    /// <returns>Sound that is valid until the next call.</returns>
    /// <exception cref="ArgumentException">Stereo with an odd number of samples.</exception>
    /// <exception cref="InvalidOperationException">After <see cref="Finish"/>, or after bytes that ended in the middle of a sample.</exception>
    public ReadOnlySpan<byte> Process(ReadOnlySpan<float> samples)
    {
        if (samples.Length % _channels != 0) throw new ArgumentException("The last frame is not whole.", nameof(samples));
        if (_cutBytes > 0) throw new InvalidOperationException("The last piece of bytes ended in the middle of a sample.");
        Begin();
        double sum = 0;
        long count = 0;
        while (!samples.IsEmpty)
        {
            var now = _input.AsSpan(0, Math.Min(samples.Length, _input.Length));
            samples[..now.Length].CopyTo(now);
            Engine.Tame(now);
            Take(now, ref sum, ref count);
            samples = samples[now.Length..];
        }
        return Ready(sum, count);
    }

    /// <summary>The last few milliseconds, when no more sound will come. A sample whose rest never came is dropped.</summary>
    /// <returns>Sound that is valid as long as this object.</returns>
    /// <exception cref="InvalidOperationException">When called again.</exception>
    public ReadOnlySpan<byte> Finish()
    {
        Begin();
        _finished = true;
        if (_resampler is not null)
            for (var rest = _resampler.Flush(); !rest.IsEmpty; rest = _resampler.Flush()) Give(rest);
        return _output.AsSpan(0, _filled);
    }

    private void Begin()
    {
        if (_finished) throw new InvalidOperationException("This sound is finished. Every conversation needs its own object.");
        _filled = 0;
    }

    private void Take(ReadOnlySpan<byte> pcm, ref double sum, ref long count)
    {
        var samples = _input.AsSpan(0, pcm.Length / 2);
        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]) / 32768f;
        Take(samples, ref sum, ref count);
    }

    private void Take(ReadOnlySpan<float> samples, ref double sum, ref long count)
    {
        foreach (var sample in samples) sum += sample * (double)sample;
        count += samples.Length;
        Give(_resampler is null ? samples : _resampler.Process(samples));
    }

    private void Give(ReadOnlySpan<float> samples)
    {
        var bytes = samples.Length * 2;
        if (_output.Length < _filled + bytes) Array.Resize(ref _output, (int)Math.Clamp((_filled + bytes) * 2L, 0, Math.Max(Array.MaxLength, _filled + bytes)));
        Pcm16.Write(samples, _output.AsSpan(_filled));
        _filled += bytes;
    }

    private ReadOnlySpan<byte> Ready(double sum, long count)
    {
        if (count > 0) LevelDb = Level.Of(sum / count);
        return _output.AsSpan(0, _filled);
    }
}

/// <summary>Samples as 16-bit little-endian numbers.</summary>
internal static class Pcm16
{
    public static void Write(ReadOnlySpan<float> samples, Span<byte> bytes)
    {
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes[(i * 2)..], (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue));
    }
}
