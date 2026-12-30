using Takt.Containers;

namespace Takt;

internal enum Verdict { Fine, TooLong, Unsupported, Damaged }

/// <summary>One encoded packet: where its bytes lie, how many frames it holds and how many of them at its end the container asks to drop.</summary>
/// <remarks>A joined packet lies in <see cref="Track.Joined"/>, because in the file it is in pieces. A header is no sound but the start of another stream in the same file.</remarks>
internal readonly record struct Packet(int Offset, int Length, int Frames, int DropFrames = 0, bool Joined = false, bool Header = false);

/// <summary>The first audio track of a file: what it is, how long it plays and, where we take the file apart ourselves, where its packets lie.</summary>
internal sealed class Track(RecordingFormat format, TimeSpan most, bool keepPackets)
{
    private double _seconds, _trimmed, _last;

    public RecordingFormat Format { get; } = format;
    public Verdict Verdict { get; private set; }
    public string Problem { get; private set; } = "";
    public RecordingCodec Codec { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public bool Complete { get; set; } = true;

    /// <summary>Codec setup kept by the container: OpusHead, the AAC AudioSpecificConfig or the FLAC header as Ogg carries it.</summary>
    public byte[] Setup { get; set; } = [];

    /// <summary>Frames the container asks to drop from the start, at <see cref="SampleRate"/>.</summary>
    public int Priming { get; set; }

    /// <summary>Frames to play after the priming, at <see cref="SampleRate"/>; -1 when the container does not say.</summary>
    public long Frames { get; set; } = -1;

    /// <summary>The stretches to play, in seconds from the start of the first packet, when there are several.</summary>
    public List<(double From, double To)> Parts { get; } = [];

    /// <summary>
    /// What was measured is exactly what will be decoded. Empty for WAV and for Vorbis and FLAC in Ogg, which the decoder reads by itself.
    /// </summary>
    public List<Packet> Packets { get; } = [];

    /// <summary>Copies of the packets that the file holds in pieces.</summary>
    public MemoryStream Joined { get; } = new();

    public bool KeepsPackets => keepPackets;

    /// <summary>Seconds of sound found so far, before <see cref="Trim"/>.</summary>
    public double Seconds => _seconds;

    public RecordingInfo Info => new(Format, Codec, SampleRate, Channels, TimeSpan.FromSeconds(Math.Clamp(_seconds - _trimmed, 0, TimeSpan.MaxValue.TotalSeconds / 2)), Complete);

    /// <summary>
    /// Counts a stretch of sound. False once the recording is over the limit and there is no point in reading on. What is counted is never
    /// taken back while reading, so no file can hide sound behind instructions to drop it.
    /// </summary>
    public bool Add(double seconds)
    {
        _seconds += seconds;
        _last = seconds;
        // A second of grace: the padding that is trimmed at the end is not known yet, and the decoder has the last word anyway.
        if (_seconds <= most.TotalSeconds + 1) return true;
        Verdict = Verdict.TooLong;
        return false;
    }

    public bool Add(double seconds, Packet packet)
    {
        if (keepPackets) Packets.Add(packet);
        return Add(seconds);
    }

    /// <summary>Notes sound that the file asks not to play.</summary>
    public void Trim(double seconds) => _trimmed += Math.Max(0, seconds);

    /// <summary>Drops the end of the last Opus packet, at most all of it and only once.</summary>
    public void DropEnd(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, _last);
        _last = 0;
        Trim(seconds);
        if (seconds > 0 && Packets.Count > 0) Packets[^1] = Packets[^1] with { DropFrames = (int)Math.Round(seconds * OpusPacket.Rate) };
    }

    /// <summary>Leaves out the last frames of the stream, whole packets and the end of the last one that stays. Does not count them.</summary>
    public void CutEnd(long frames)
    {
        while (frames > 0 && Packets.Count > 0 && Packets[^1] is { Header: false } last)
        {
            if (last.Frames > frames) Packets[^1] = last with { DropFrames = Math.Max(last.DropFrames, (int)frames) };
            else Packets.RemoveAt(Packets.Count - 1);
            frames -= last.Frames;
        }
    }

    /// <summary>Copies bytes that do not lie together in the file.</summary>
    public Packet Join(ReadOnlySpan<byte> bytes, int frames, bool header = false)
    {
        var packet = new Packet((int)Joined.Length, bytes.Length, frames, Joined: true, Header: header);
        Joined.Write(bytes);
        return packet;
    }

    public Track Damaged(string problem) => Stop(Verdict.Damaged, problem);

    public Track Unsupported(string problem) => Stop(Verdict.Unsupported, problem);

    private Track Stop(Verdict verdict, string problem)
    {
        (Verdict, Problem) = (verdict, problem);
        return this;
    }

    public static RecordingFormat? Detect(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return RecordingFormat.WebM;
        if (Mp4.Matches(data)) return RecordingFormat.Mp4;
        if (data.StartsWith("OggS"u8)) return RecordingFormat.Ogg;
        if (data.StartsWith("fLaC"u8)) return RecordingFormat.Flac;
        if (data.Length >= 12 && (data.StartsWith("RIFF"u8) || data.StartsWith("RF64"u8)) && data[8..12].SequenceEqual("WAVE"u8)) return RecordingFormat.Wav;
        // Some programs put the tag of an MP3 before a FLAC as well.
        if (Mp3.TagsEnd(data) is > 0 and var end) return end < data.Length && data[(int)end..].StartsWith("fLaC"u8) ? RecordingFormat.Flac : RecordingFormat.Mp3;
        return Mp3.Matches(data) ? RecordingFormat.Mp3 : null;
    }

    /// <summary>False when more bytes could still change what <see cref="Detect"/> says.</summary>
    public static bool IsCertain(ReadOnlySpan<byte> data) => data.Length >= Mp3.FarthestStart * 2 && Mp3.TagsEnd(data) + 4 <= data.Length;

    public static Track Read(ReadOnlySpan<byte> data, TimeSpan most, bool keepPackets)
    {
        if (Detect(data) is not { } format) return new Track(default, most, false).Damaged("no known signature");
        var track = new Track(format, most, keepPackets);
        switch (format)
        {
            case RecordingFormat.WebM: WebM.Read(data, track); break;
            case RecordingFormat.Mp4: Mp4.Read(data, track); break;
            case RecordingFormat.Ogg: Ogg.Read(data, track); break;
            case RecordingFormat.Mp3: Mp3.Read(data, track); break;
            case RecordingFormat.Flac: Flac.Read(data, track); break;
            default: Wav.Read(data, track); break;
        }
        if (track.Verdict != Verdict.Fine) return track;
        var played = track._seconds - track._trimmed;
        if (played <= 0) track.Damaged("there is no sound in it");
        else if (played > most.TotalSeconds + 0.001) track.Verdict = Verdict.TooLong; // the sum of many packets is never exact
        return track;
    }
}
