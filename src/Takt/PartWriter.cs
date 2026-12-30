namespace Takt;

/// <summary>
/// Writes the finished sound to one file, or to several when a part may not be longer than a given time. Every part but the last ends
/// in the quietest moment near the place where it should end, so that no word is cut in half.
/// </summary>
/// <param name="request">What the files should be.</param>
/// <param name="rate">Samples a second.</param>
/// <param name="expected">Measured length of the recording in seconds. It only plans; the sound that comes decides.</param>
/// <param name="longest">Longest part in seconds, at least 5; null for one file.</param>
/// <param name="room">The most bytes to reserve before the sound comes, because a small file can promise much.</param>
/// <param name="offset">What was left out before the first sample.</param>
internal sealed class PartWriter(RecordingRequest request, int rate, double expected, double? longest, long room, TimeSpan offset = default) : IDisposable
{
    private const double Pause = 0.4;       // seconds: a gap between sentences is longer, a gap inside a word is shorter
    private const double LongestSearch = 30; // people pause for breath much more often
    private const int Steps = 100;          // places a second to look at

    private readonly List<RecordingPart> _parts = [];
    private readonly int _channels = request.Channels;
    private readonly long _search = longest is { } l ? (long)(Math.Min(LongestSearch, l / 3) * rate) : 0; // frames
    private float[]? _held;                 // sound in which the cut will be chosen
    private int _holding;
    private long _start, _written;          // frames before this part and in it
    private long _finished;                 // bytes of the finished parts
    private long _searchFrom;
    private MemoryStream? _file;
    private Sink? _sink;
    private Level? _level;
    private Variation? _variation;

    /// <summary>Bytes of all parts so far.</summary>
    public long Length => _finished + (_file?.Length ?? 0);

    /// <summary>How long the finished parts play.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(_start / (double)rate);

    public void Write(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            if (_sink is null) Open();
            if (_written < _searchFrom)
            {
                var now = samples[..((int)Math.Min(samples.Length / _channels, _searchFrom - _written) * _channels)];
                Put(now);
                samples = samples[now.Length..];
                continue;
            }
            _held ??= new float[_search * _channels];
            if (_holding == _held.Length) // only now: a part may be exactly as long as allowed when nothing more comes
            {
                var cut = Quietest(_held) * _channels;
                Put(_held.AsSpan(0, cut));
                Close();
                Open();
                Put(_held.AsSpan(cut));
                _holding = 0;
                continue;
            }
            var more = samples[..Math.Min(samples.Length, _held.Length - _holding)];
            more.CopyTo(_held.AsSpan(_holding));
            _holding += more.Length;
            samples = samples[more.Length..];
        }
    }

    public IReadOnlyList<RecordingPart> Finish()
    {
        if (_sink is null) Open();
        if (_holding > 0) Put(_held.AsSpan(0, _holding));
        Close();
        return _parts;
    }

    private void Open()
    {
        var left = expected - _start / (double)rate;
        var part = left; // seconds
        _searchFrom = long.MaxValue;
        if (longest is { } most)
        {
            var search = _search / (double)rate;
            // Parts of about the same length, so that the last one is not a lonely word. The search begins before the place where the
            // part should end and never reaches past the longest, also after the rest of the previous search, which is at most a third.
            // When this should be the last part, the search waits at the very end for sound that nobody expected.
            _searchFrom = (long)Math.Round(most * rate, 3) - _search; // rounded first: 6.999... seconds are 7
            if (left > most) _searchFrom = Math.Min(_searchFrom, (long)((left / Math.Ceiling(left / (most - search / 2)) - search / 2) * rate));
            part = Math.Min(left, (_searchFrom + _search) / (double)rate);
        }
        var header = request.Output == RecordingOutput.Wav ? 44 : 0;
        _file = new MemoryStream(request.Output is RecordingOutput.Wav or RecordingOutput.Pcm
            ? (int)Math.Clamp(header + (long)Math.Ceiling(part * rate - 0.01) * 2 * _channels, header, Math.Min(Engine.MostBytes, room)) : 0);
        _sink = Sink.Open(_file, request, rate);
        _level = new Level(rate, _channels);
        _variation = new Variation(rate, _channels);
        _written = 0;
    }

    private void Put(ReadOnlySpan<float> samples)
    {
        _written += samples.Length / _channels;
        _level!.Add(samples);
        _variation!.Add(samples);
        _sink!.Write(samples);
    }

    private void Close()
    {
        _sink!.Finish();
        _parts.Add(new(_file!.Length == _file.Capacity ? _file.GetBuffer() : _file.ToArray(),
            offset + TimeSpan.FromSeconds(_start / (double)rate), TimeSpan.FromSeconds(_written / (double)rate), _level!.Decibels) { VariationDb = _variation!.Decibels });
        _start += _written;
        _finished += _file.Length;
        Dispose();
    }

    /// <summary>The middle of the quietest <see cref="Pause"/>, in frames from the beginning of the sound.</summary>
    private int Quietest(ReadOnlySpan<float> sound)
    {
        var step = rate / Steps * _channels;
        var power = new double[sound.Length / step];
        for (var i = 0; i < power.Length; i++)
            foreach (var sample in sound.Slice(i * step, step)) power[i] += sample * (double)sample;
        var wide = (int)(Pause * Steps);
        double now = 0, least = double.MaxValue;
        var best = 0;
        for (var i = 0; i < power.Length; i++)
        {
            now += power[i];
            if (i >= wide) now -= power[i - wide];
            if (i < wide - 1 || now >= least) continue;
            (least, best) = (now, i + 1 - wide / 2);
        }
        return best * (step / _channels);
    }

    public void Dispose()
    {
        _sink?.Dispose();
        _file?.Dispose();
        (_sink, _file) = (null, null);
    }
}
