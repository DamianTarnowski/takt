using System.Buffers.Binary;
using OneAudio;

namespace Takt;

/// <summary>Decodes block by block, mixes the channels, resamples and encodes. Only the finished files are held in memory.</summary>
internal static class Engine
{
    private const int Block = 4096;
    private const int LargestFile = 2_000_000_000; // an array ends a little above this
    private const double Tolerance = 0.1; // seconds that padding and trimming may take without the recording being called incomplete

    public static RecordingResult Process(ReadOnlyMemory<byte> data, Track track, RecordingRequest request, RecordingLimits limits, TimeSpan? longestPart, CancellationToken ct)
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
            var room = Math.Max(16 << 20, 64L * data.Length);
            var direct = request.TrimSilence ? request with { Output = RecordingOutput.Pcm } : request;
            using var output = new PartWriter(direct, to, track.Info.Duration.TotalSeconds, request.TrimSilence ? null : longestPart?.TotalSeconds, room);
            var resampler = from == to ? null : new Resampler(from, to, request.Channels);
            var most = (long)((limits.MaxDuration.TotalSeconds + Tolerance) * from);
            var sound = new float[Block * decoder.Format.Channels];
            var mixed = new float[Block * request.Channels];
            long frames = 0;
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
                if (output.Length > LargestFile) return new RecordingResult.Rejected(RecordingRejection.TooLong, $"The recording does not fit in one {request.Output} file in memory.");
                Tame(sound.AsSpan(0, read * decoder.Format.Channels));
                Mix(sound.AsSpan(0, read * decoder.Format.Channels), decoder.Format.Channels, mixed, request.Channels);
                var input = mixed.AsSpan(0, read * request.Channels);
                output.Write(resampler is null ? input : resampler.Process(input));
            }
            if (frames == 0) return broken is null ? new RecordingResult.Rejected(RecordingRejection.Damaged, $"The {track.Format} file is damaged: there is no sound in it.") : Refuse(broken, track);
            if (resampler is not null)
                for (var rest = resampler.Flush(); !rest.IsEmpty; rest = resampler.Flush()) output.Write(rest);
            if (broken is not null || frames / (double)from < track.Info.Duration.TotalSeconds - Tolerance) track.Complete = false;
            if (!track.Complete && !limits.AcceptIncomplete) return Recording.Incomplete(track);
            var parts = output.Finish();
            var (duration, begin) = (output.Duration, TimeSpan.Zero);
            if (request.TrimSilence)
            {
                var pcm = parts[0].Bytes;
                var (start, end) = Silence.Around(pcm, request.Channels, to);
                begin = TimeSpan.FromSeconds(start / (double)to);
                using var trimmed = new PartWriter(request, to, (end - start) / (double)to, longestPart?.TotalSeconds, room, begin);
                for (var at = start; at < end; at += Block)
                {
                    ct.ThrowIfCancellationRequested();
                    var now = mixed.AsSpan(0, Math.Min(Block, end - at) * request.Channels);
                    for (var i = 0; i < now.Length; i++) now[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan((at * request.Channels + i) * 2)) / 32768f;
                    trimmed.Write(now);
                }
                parts = trimmed.Finish();
                duration = trimmed.Duration;
            }
            return longestPart is null
                ? new RecordingResult.Done(parts[0].Bytes, request.Output, duration, track.Complete, parts[0].LoudestDb, track.Info) { Start = begin }
                : new RecordingResult.Split(parts, request.Output, duration, track.Complete, track.Info);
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

    /// <summary>A WAV or a hostile Vorbis file can hold anything, infinity and "not a number" included, and a filter would spread it.</summary>
    internal static void Tame(Span<float> samples)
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
            return Of(power);
        }
    }

    public static double Of(double power) => power <= 1e-12 ? -120 : Math.Round(Math.Min(0, 10 * Math.Log10(power)), 1);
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
        RecordingOutput.Pcm => new Wav(file, request.Channels, rate, header: false),
        _ => new Wav(file, request.Channels, rate, header: true),
    };

    private sealed class Wav(MemoryStream file, int channels, int rate, bool header) : Sink
    {
        private const int Header = 44;
        private readonly byte[] _bytes = new byte[8192];
        private bool _begun = !header;

        public override void Write(ReadOnlySpan<float> samples)
        {
            Begin();
            while (!samples.IsEmpty)
            {
                var part = samples[..Math.Min(samples.Length, _bytes.Length / 2)];
                Pcm16.Write(part, _bytes);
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
            if (!header) return;
            Begin();
            var start = file.GetBuffer().AsSpan(0, Header);
            "RIFF"u8.CopyTo(start);
            BinaryPrimitives.WriteUInt32LittleEndian(start[4..], (uint)(file.Length - 8));
            "WAVEfmt "u8.CopyTo(start[8..]);
            BinaryPrimitives.WriteInt32LittleEndian(start[16..], 16);
            BinaryPrimitives.WriteInt16LittleEndian(start[20..], 1);
            BinaryPrimitives.WriteInt16LittleEndian(start[22..], (short)channels);
            BinaryPrimitives.WriteInt32LittleEndian(start[24..], rate);
            BinaryPrimitives.WriteInt32LittleEndian(start[28..], rate * channels * 2);
            BinaryPrimitives.WriteInt16LittleEndian(start[32..], (short)(channels * 2));
            BinaryPrimitives.WriteInt16LittleEndian(start[34..], 16);
            "data"u8.CopyTo(start[36..]);
            BinaryPrimitives.WriteUInt32LittleEndian(start[40..], (uint)(file.Length - Header));
        }
    }
}
