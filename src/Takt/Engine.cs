using System.Buffers.Binary;
using OneAudio;

namespace Takt;

/// <summary>Decodes block by block, mixes the channels, resamples and encodes. Only the finished files are held in memory.</summary>
internal static class Engine
{
    private const int Block = 4096;
    private const int MostFailures = 1000; // packets the decoder may choke on before we stop trying the next one
    private const double Tolerance = 0.1;  // seconds that padding and trimming may take without the recording being called incomplete

    /// <summary>All files of one recording together. One of them could not be much larger, because an array ends a little above this.</summary>
    public const int MostBytes = 2_000_000_000;

    public static RecordingResult Process(ReadOnlyMemory<byte> data, Track track, RecordingRequest request, RecordingLimits limits, TimeSpan? longestPart, CancellationToken ct)
    {
        long from = 0, to = long.MaxValue;
        if (request.TrimSilence)
        {
            // Twice through the recording, because what counts as silence is known only at its end, and the sound itself would take much memory.
            using var first = Sound.Open(data, track, request.Channels, limits, 0, long.MaxValue, out var no);
            if (first is null) return no!;
            // Judged by what will come out: a whistle of 12 kHz is not there any more at a rate of 16 kHz.
            var rate = Math.Min(first.Rate, Rate(request, first.Rate));
            var silence = new Silence(rate, request.Channels);
            var resampler = first.Rate == rate ? null : new Resampler(first.Rate, rate, request.Channels);
            for (var sound = first.Read(ct); !sound.IsEmpty; sound = first.Read(ct)) silence.Add(resampler is null ? sound : resampler.Process(sound));
            if (first.Refusal(track, limits) is { } refusal) return refusal;
            if (resampler is not null)
                for (var rest = resampler.Flush(); !rest.IsEmpty; rest = resampler.Flush()) silence.Add(rest);
            var (begin, end) = silence.Around();
            (from, to) = ((long)Math.Round(begin * first.Rate), (long)Math.Min(first.Played, Math.Round(end * first.Rate)));
        }
        using (var source = Sound.Open(data, track, request.Channels, limits, from, to, out var no))
        {
            if (source is null) return no!;
            var rate = Rate(request, source.Rate);
            var expected = to == long.MaxValue ? track.Info.Duration.TotalSeconds : (to - from) / (double)source.Rate;
            var start = TimeSpan.FromSeconds(from / (double)source.Rate);
            using var output = new PartWriter(request, rate, expected, longestPart?.TotalSeconds, Math.Max(16 << 20, 64L * data.Length), start);
            var resampler = source.Rate == rate ? null : new Resampler(source.Rate, rate, request.Channels);
            for (var sound = source.Read(ct); !sound.IsEmpty; sound = source.Read(ct))
            {
                output.Write(resampler is null ? sound : resampler.Process(sound));
                if (output.Length > MostBytes) return new RecordingResult.Rejected(RecordingRejection.TooLong, $"As {request.Output} the recording does not fit in memory.");
            }
            if (!request.TrimSilence && source.Refusal(track, limits) is { } refusal) return refusal;
            if (resampler is not null)
                for (var rest = resampler.Flush(); !rest.IsEmpty; rest = resampler.Flush()) output.Write(rest);
            var parts = output.Finish();
            return longestPart is null
                ? new RecordingResult.Done(parts[0].Bytes, request.Output, parts[0].Duration, track.Complete, parts[0].LoudestDb, track.Info) { SampleRate = rate, Start = start, VariationDb = parts[0].VariationDb }
                : new RecordingResult.Split(parts, request.Output, output.Duration, track.Complete, track.Info) { SampleRate = rate };
        }
    }

    private static int Rate(RecordingRequest request, int source) => request.Output == RecordingOutput.Opus ? 48_000 : Math.Clamp(request.SampleRate ?? source, 8_000, 192_000);

    /// <summary>The decoded sound with the wanted number of channels, without what the file or we ask to leave out.</summary>
    private sealed class Sound : IDisposable
    {
        private readonly IAudioDecoder _decoder;
        private readonly Track _track;
        private readonly int _channels;
        private readonly long _most, _from, _to;
        private readonly float[] _sound, _mixed;
        private long _read;
        private int _part, _failures;
        private bool _tooLong;
        private Exception? _broken;

        private Sound(IAudioDecoder decoder, Track track, int channels, RecordingLimits limits, long from, long to)
        {
            (_decoder, _track, _channels, _from, _to, Rate) = (decoder, track, channels, from, to, decoder.Format.SampleRate);
            _most = (long)((limits.MaxDuration.TotalSeconds + Tolerance) * Rate);
            (_sound, _mixed) = (new float[Block * decoder.Format.Channels], new float[Block * channels]);
        }

        public int Rate { get; }

        /// <summary>Frames that the file wants to be played, found so far.</summary>
        public long Played { get; private set; }

        public static Sound? Open(ReadOnlyMemory<byte> data, Track track, int channels, RecordingLimits limits, long from, long to, out RecordingResult? no)
        {
            no = null;
            try
            {
                return new(Codecs.Open(data, track), track, channels, limits, from, to);
            }
            catch (Exception e) when (IsBadFile(e))
            {
                no = Refuse(e, track);
                return null;
            }
        }

        /// <summary>The next stretch, valid until the next call. Empty at the end.</summary>
        public ReadOnlySpan<float> Read(CancellationToken ct)
        {
            while (Played < _to)
            {
                ct.ThrowIfCancellationRequested();
                int read;
                try
                {
                    read = _decoder.Read(_sound);
                }
                catch (Exception e) when (IsBadFile(e))
                {
                    // A broken packet takes only itself. Where the decoder reads the file alone, we cannot know what it would do next. And
                    // in an edited recording all that follows would move, so that something that was cut out could come back.
                    _broken = e;
                    if (_track.Packets.Count == 0 || _track.Parts.Count > 0 || ++_failures > MostFailures) return default;
                    continue;
                }
                if (read <= 0) return default;
                if (_read + read > _most) { _tooLong = true; return default; }
                var sound = _sound.AsSpan(0, read * _decoder.Format.Channels);
                Tame(sound);
                Mix(sound, _decoder.Format.Channels, _mixed, _channels);
                var frames = Choose(read);
                if (frames.Length > 0) return frames;
            }
            return default;
        }

        /// <summary>What to answer when all has been read and it will not do. Notes on the track whether something is missing.</summary>
        public RecordingResult.Rejected? Refusal(Track track, RecordingLimits limits)
        {
            if (_tooLong) return Recording.TooLong(limits);
            if (Played == 0) return _broken is null ? new(RecordingRejection.Damaged, $"The {track.Format} file is damaged: there is no sound in it.") : Refuse(_broken, track);
            if (_broken is not null || Played / (double)Rate < track.Info.Duration.TotalSeconds - Tolerance) track.Complete = false;
            return track.Complete || limits.AcceptIncomplete ? null : Recording.Incomplete(track);
        }

        /// <summary>Moves what should be played to the front of the block.</summary>
        private ReadOnlySpan<float> Choose(int read)
        {
            var kept = 0;
            for (var at = 0; at < read;)
            {
                long begin = 0, end = long.MaxValue;
                if (_track.Parts.Count > 0)
                {
                    if (_part == _track.Parts.Count) break;
                    (begin, end) = ((long)Math.Round(_track.Parts[_part].From * Rate), (long)Math.Round(_track.Parts[_part].To * Rate));
                }
                var first = (int)Math.Clamp(begin - _read, at, read);
                var last = (int)Math.Clamp(end - _read, first, read);
                // The same for the part that is left when the silence is cut off, counted in what is played.
                var skip = (int)Math.Clamp(_from - Played, 0, last - first);
                var most = (int)Math.Clamp(_to - Played, skip, last - first);
                _mixed.AsSpan((first + skip) * _channels, (most - skip) * _channels).CopyTo(_mixed.AsSpan(kept * _channels));
                kept += most - skip;
                Played += last - first;
                at = last;
                if (last < read) _part++;
            }
            _read += read;
            return _mixed.AsSpan(0, kept * _channels);
        }

        public void Dispose() => _decoder.Dispose();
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

/// <summary>The loudest tenth of a second, wherever it begins, to a hundredth of a second.</summary>
internal sealed class Level(int rate, int channels)
{
    private readonly int _step = rate / 100 * channels;
    private readonly double[] _last = new double[10]; // sums of the last ten steps
    private double _sum, _loudest;
    private int _count;
    private long _steps;

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            if (float.IsFinite(sample)) _sum += sample * (double)sample;
            if (++_count < _step) continue;
            _last[_steps++ % _last.Length] = _sum;
            (_sum, _count) = (0, 0);
            if (_steps >= _last.Length) _loudest = Math.Max(_loudest, _last.Sum() / (_last.Length * _step));
        }
    }

    /// <summary>The end that does not fill a step counts together with the steps before it, of which the oldest then counts only in part.</summary>
    public double Decibels
    {
        get
        {
            var (sum, samples) = (_last.Sum() + _sum, _steps * _step + _count);
            if (_steps >= _last.Length) (sum, samples) = (sum - _last[_steps % _last.Length] * _count / _step, _last.Length * _step);
            return Of(Math.Max(_loudest, sum / Math.Max(1, samples)));
        }
    }

    public static double Of(double power) => power <= 1e-12 ? -120 : Math.Round(Math.Min(0, 10 * Math.Log10(power)), 1);
}

/// <summary>
/// How far the loud moments stand above the quiet ones between 300 and 3400 Hz, where speech is. A fan, a hum or the hiss of a microphone
/// always sounds the same there, while people speak in syllables and stop for breath. Below 300 Hz every room rumbles up and down.
/// </summary>
internal sealed class Variation(int rate, int channels)
{
    // Every channel by itself: two that move against each other would add up to silence, and a hum in one would drown the voice in the other.
    private readonly Ear[] _ears = [.. Enumerable.Range(0, channels).Select(_ => new Ear(rate))];

    public void Add(ReadOnlySpan<float> samples)
    {
        for (var c = 0; c < channels; c++)
            for (var i = c; i < samples.Length; i += channels) _ears[c].Add(samples[i]);
    }

    /// <summary>Of the channel that changes most. Null below one second, because a short word may fill all of it.</summary>
    public double? Decibels => _ears.Max(e => e.Decibels);

    private sealed class Ear(int rate)
    {
        private readonly Filter _low = new(rate, 300, high: true), _high = new(rate, Math.Min(3400, rate * 0.45), high: false);
        private readonly float[] _last = new float[10]; // the last ten steps, which are hundredths of a second
        private readonly List<float> _tenths = [];
        private double _sum;
        private float _loudest;
        private long _heard, _stepEnds = (rate + 99) / 100;
        private int _count, _steps;

        public void Add(float sample)
        {
            var heard = _high.Next(_low.Next(float.IsFinite(sample) ? sample : 0));
            _sum += heard * heard;
            _count++;
            if (++_heard < _stepEnds) return;
            _last[_steps++ % _last.Length] = (float)(_sum / _count);
            (_sum, _count) = (0, 0);
            _stepEnds = ((_steps + 1L) * rate + 99) / 100; // a hundred of them are a second also where one is not a whole number of samples
            // The fifth loudest of the last ten steps, wherever a word begins: it lasts longer than a click, which is in four of them at most.
            Span<float> sorted = stackalloc float[10];
            _last.CopyTo(sorted);
            sorted.Sort();
            _loudest = Math.Max(_loudest, sorted[^5]);
            if (_steps % _last.Length == 0) _tenths.Add(_last.Average());
        }

        public double? Decibels
        {
            get
            {
                if (_tenths.Count < 10) return null;
                _tenths.Sort();
                return Math.Round(Math.Max(0, Level.Of(_loudest) - Level.Of(_tenths[_tenths.Count / 10])), 1);
            }
        }
    }

    /// <summary>Second order, 12 dB for every octave.</summary>
    private sealed class Filter
    {
        private readonly double _b0, _b1, _a1, _a2;
        private double _x, _y;

        public Filter(int rate, double frequency, bool high)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * frequency / rate);
            var alpha = sin / Math.Sqrt(2);
            var a0 = 1 + alpha;
            _b0 = (high ? 1 + cos : 1 - cos) / 2 / a0;
            _b1 = high ? -2 * _b0 : 2 * _b0;
            (_a1, _a2) = (-2 * cos / a0, (1 - alpha) / a0);
        }

        public double Next(double sample)
        {
            var result = _b0 * sample + _x;
            _x = _b1 * sample - _a1 * result + _y;
            _y = _b0 * sample - _a2 * result;
            // After the sound ends the filter would go on for ever with numbers so small that they are slow to calculate with.
            if (Math.Abs(_x) < 1e-30) _x = 0;
            if (Math.Abs(_y) < 1e-30) _y = 0;
            return result;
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
