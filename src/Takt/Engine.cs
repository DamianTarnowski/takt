using System.Buffers.Binary;
using OneAudio;

namespace Takt;

/// <summary>Decodes block by block, mixes the channels, resamples and encodes. Only the finished file is held in memory.</summary>
internal static class Engine
{
    private const int Block = 4096;
    private const int LargestFile = 2_000_000_000; // an array ends a little above this
    private const double Tolerance = 0.1; // seconds that padding and trimming may take without the recording being called incomplete

    public static RecordingResult Process(ReadOnlyMemory<byte> data, Track track, RecordingRequest request, RecordingLimits limits, CancellationToken ct)
    {
        IAudioDecoder decoder;
        try
        {
            decoder = Codecs.Open(data, track);
        }
        catch (Exception e) when (IsBadFile(e))
        {
            return Refuse(e, track);
        }
        using (decoder)
        {
            var from = decoder.Format.SampleRate;
            var to = request.Output == RecordingOutput.Opus ? 48_000 : request.SampleRate ?? from;
            if (to is < 8_000 or > 192_000) to = Math.Clamp(to, 8_000, 192_000);
            using var file = new MemoryStream((int)Math.Min(Array.MaxLength, Expected(data.Length, track, request, to)));
            using var sink = Sink.Open(file, request, to);
            var level = new Level(to, request.Channels);
            var resampler = from == to ? null : new Resampler(from, to, request.Channels);
            var most = (long)((limits.MaxDuration.TotalSeconds + Tolerance) * from);
            var sound = new float[Block * decoder.Format.Channels];
            var mixed = new float[Block * request.Channels];
            long frames = 0, written = 0;
            Exception? broken = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read;
                try
                {
                    read = decoder.Read(sound);
                }
                catch (Exception e) when (IsBadFile(e))
                {
                    broken = e;
                    break;
                }
                if (read <= 0) break;
                frames += read;
                if (frames > most) return Recording.TooLong(limits);
                if (file.Length > LargestFile) return new RecordingResult.Rejected(RecordingRejection.TooLong, $"The recording does not fit in one {request.Output} file in memory.");
                Tame(sound.AsSpan(0, read * decoder.Format.Channels));
                Mix(sound.AsSpan(0, read * decoder.Format.Channels), decoder.Format.Channels, mixed, request.Channels);
                var input = mixed.AsSpan(0, read * request.Channels);
                Write(resampler is null ? input : resampler.Process(input));
            }
            if (frames == 0) return broken is null ? new RecordingResult.Rejected(RecordingRejection.Damaged, $"The {track.Format} file is damaged: there is no sound in it.") : Refuse(broken, track);
            if (resampler is not null)
                for (var rest = resampler.Flush(); !rest.IsEmpty; rest = resampler.Flush()) Write(rest);
            if (broken is not null || frames / (double)from < track.Info.Duration.TotalSeconds - Tolerance) track.Complete = false;
            if (!track.Complete && !limits.AcceptIncomplete) return Recording.Incomplete(track);
            sink.Finish();
            return new RecordingResult.Done(file.Length == file.Capacity ? file.GetBuffer() : file.ToArray(), request.Output,
                TimeSpan.FromSeconds(written / (double)to), track.Complete, level.Decibels, track.Info);

            void Write(ReadOnlySpan<float> samples)
            {
                written += samples.Length / request.Channels;
                level.Add(samples);
                sink.Write(samples);
            }
        }
    }

    /// <summary>
    /// Everything the decoder may say about a bad file. It has its own exceptions, but it reads what strangers send, so a mistake inside it
    /// must not become an exception in the program that called us.
    /// </summary>
    private static bool IsBadFile(Exception e) => e is not (OperationCanceledException or OutOfMemoryException);

    private static RecordingResult.Rejected Refuse(Exception e, Track track) => e switch
    {
        UnsupportedAudioFormatException => new(RecordingRejection.UnsupportedCodec, $"The {track.Format} file cannot be decoded: {e.Message}"),
        OneAudioException => new(RecordingRejection.Damaged, $"The {track.Format} file is damaged: {e.Message}"),
        _ => new(RecordingRejection.Damaged, $"The {track.Format} file made the decoder fail with {e.GetType().Name}."),
    };

    /// <summary>
    /// Room for the result, to the byte when the measured length is right, so that nothing is copied. A small file that promises much
    /// gets little at first and more as the sound really comes.
    /// </summary>
    private static long Expected(int size, Track track, RecordingRequest request, int rate) => request.Output == RecordingOutput.Wav
        ? Math.Min(44 + (long)Math.Ceiling(track.Info.Duration.TotalSeconds * rate - 0.01) * 2 * request.Channels, Math.Max(16 << 20, 64L * size))
        : 0;

    /// <summary>A WAV or a hostile Vorbis file can hold anything, infinity and "not a number" included, and a filter would spread it.</summary>
    private static void Tame(Span<float> samples)
    {
        foreach (ref var sample in samples) sample = float.IsNaN(sample) ? 0 : Math.Clamp(sample, -4, 4);
    }

    private static void Mix(ReadOnlySpan<float> from, int channels, Span<float> to, int wanted)
    {
        if (channels == wanted) { from.CopyTo(to); return; }
        for (int i = 0, o = 0; i < from.Length; i += channels, o += wanted)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++) sum += from[i + c];
            for (var c = 0; c < wanted; c++) to[o + c] = sum / channels;
        }
    }
}

/// <summary>The loudest tenth of a second.</summary>
internal sealed class Level(int rate, int channels)
{
    private readonly int _window = rate / 10 * channels;
    private double _sum, _loudest;
    private int _count;
    private bool _full;

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            if (float.IsFinite(sample)) _sum += sample * (double)sample;
            if (++_count < _window) continue;
            (_loudest, _sum, _count, _full) = (Math.Max(_loudest, _sum / _window), 0, 0, true);
        }
    }

    public double Decibels
    {
        get
        {
            var power = _full || _count == 0 ? _loudest : _sum / _count; // shorter than one window
            return power <= 1e-12 ? -120 : Math.Round(Math.Min(0, 10 * Math.Log10(power)), 1);
        }
    }
}

/// <summary>Writes the finished file.</summary>
internal abstract class Sink : IDisposable
{
    public abstract void Write(ReadOnlySpan<float> samples);

    public abstract void Finish();

    public virtual void Dispose() { }

    public static Sink Open(MemoryStream file, RecordingRequest request, int rate) => request.Output switch
    {
        RecordingOutput.Flac => new Codecs.Flac(file, request.Channels, rate),
        RecordingOutput.Opus => new Codecs.Opus(file, request),
        _ => new Wav(file, request.Channels, rate),
    };

    private sealed class Wav(MemoryStream file, int channels, int rate) : Sink
    {
        private const int Header = 44;
        private readonly byte[] _bytes = new byte[8192];
        private bool _begun;

        public override void Write(ReadOnlySpan<float> samples)
        {
            Begin();
            while (!samples.IsEmpty)
            {
                var part = samples[..Math.Min(samples.Length, _bytes.Length / 2)];
                for (var i = 0; i < part.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(_bytes.AsSpan(i * 2), (short)Math.Clamp(MathF.Round(part[i] * 32768f), short.MinValue, short.MaxValue));
                file.Write(_bytes, 0, part.Length * 2);
                samples = samples[part.Length..];
            }
        }

        private void Begin()
        {
            if (_begun) return;
            _begun = true;
            file.Write(new byte[Header]);
        }

        public override void Finish()
        {
            Begin();
            var header = file.GetBuffer().AsSpan(0, Header);
            "RIFF"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)(file.Length - 8));
            "WAVEfmt "u8.CopyTo(header[8..]);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
            BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
            BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
            BinaryPrimitives.WriteInt32LittleEndian(header[24..], rate);
            BinaryPrimitives.WriteInt32LittleEndian(header[28..], rate * channels * 2);
            BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)(channels * 2));
            BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
            "data"u8.CopyTo(header[36..]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..], (uint)(file.Length - Header));
        }
    }
}
