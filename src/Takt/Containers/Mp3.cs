using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>MPEG audio Layer III, with ID3 tags around it. Every frame is visited, because the length in a header can be missing or wrong.</summary>
internal static class Mp3
{
    private static ReadOnlySpan<short> Mpeg1Rates => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static ReadOnlySpan<short> Mpeg2Rates => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    private readonly record struct Header(int Length, int Frames, int Rate, int Channels, int SideInfo);

    /// <summary>How far from the front the first frame may begin, in a file cut out of a longer one.</summary>
    public const int FarthestStart = 4096;

    private const int DecoderDelay = 529; // frames by which every decoder is late; the encoder's own delay stands in the file

    public static bool Matches(ReadOnlySpan<byte> data)
    {
        if (IsFollowed(data, toTheEnd: true)) return true;
        for (var at = 1; at < Math.Min(FarthestStart, data.Length); at++)
        {
            var next = data[at..].IndexOf((byte)0xFF);
            if (next < 0 || (at += next) >= FarthestStart) break;
            if (IsFollowed(data[at..], toTheEnd: false)) return true;
        }
        return false;
    }

    /// <summary>
    /// Two bytes of sync are too little to go by, so the next two frames have to be there as well. Where the data ends, one is enough,
    /// when we know that a frame should begin here.
    /// </summary>
    private static bool IsFollowed(ReadOnlySpan<byte> data, bool toTheEnd)
    {
        var first = default(Header);
        for (int i = 0, at = 0; i < 3; i++)
        {
            if (at + 4 > data.Length || (i > 0 && IsTag(data[at..]))) return toTheEnd && i > 0;
            if (!ReadHeader(data[at..], out var header) || (i > 0 && (header.Rate, header.Frames) != (first.Rate, first.Frames))) return false;
            if (i == 0) first = header;
            at += header.Length;
        }
        return true;
    }

    private static bool IsTag(ReadOnlySpan<byte> data) => TagLength(data) > 0 || data.StartsWith("LYRICSBEGIN"u8);

    private static long TagLength(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("TAG"u8)) return 128;
        if (data.StartsWith("APETAGEX"u8) && data.Length >= 16) return 32L + BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (data.Length < 10 || !data.StartsWith("ID3"u8) || data[3] == 0xFF || data[4] == 0xFF) return 0;
        return 10 + ((data[6] & 127) << 21 | (data[7] & 127) << 14 | (data[8] & 127) << 7 | data[9] & 127) + ((data[5] & 0x10) != 0 ? 10 : 0);
    }

    /// <summary>Where the ID3 tags at the front end, which can be behind the end of the data. Zero when there are none.</summary>
    public static long TagsEnd(ReadOnlySpan<byte> data)
    {
        long at = 0;
        while (at < data.Length && data[(int)at..].StartsWith("ID3"u8) && TagLength(data[(int)at..]) is > 0 and var length) at += length;
        return at;
    }

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        track.Codec = RecordingCodec.Mp3;
        var start = TagsEnd(data);
        if (start >= data.Length) { track.Damaged("only a tag is left of it"); return; }
        var (found, lost) = (false, false);
        long declared = -1, count = 0;
        var padding = 0;
        for (var at = (int)start; at + 4 <= data.Length;)
        {
            var rest = data[at..];
            if (!ReadHeader(rest, out var header) || (found && header.Rate != track.SampleRate) || ((!found || lost) && !IsFollowed(rest, toTheEnd: true)))
            {
                // Between two recordings put together there are the tags of both.
                if (TagLength(rest) is > 0 and var tag) { at += (int)Math.Min(tag, rest.Length); continue; }
                if (rest.StartsWith("LYRICSBEGIN"u8)) break;
                // Zeros between tag and sound are common. Anything else between frames is a hole.
                if (rest.IndexOfAnyExcept((byte)0) is var zeros and not 0)
                {
                    if (zeros < 0) break;
                    at += zeros;
                    continue;
                }
                if (found) (lost, track.Complete) = (true, false);
                var next = rest[1..].IndexOf((byte)0xFF);
                if (next < 0) break;
                at += 1 + next;
                continue;
            }
            lost = false;
            var isInfo = ReadInfoFrame(rest, header, out var frames, out var before, out var after);
            if (isInfo)
            {
                Finish(declared, count, padding, track);
                (declared, count, padding) = (frames, 0, after);
            }
            if (!found)
            {
                (found, track.SampleRate, track.Channels) = (true, header.Rate, header.Channels);
                if (isInfo) track.Priming = before;
            }
            if (!isInfo)
            {
                if (header.Length > rest.Length) { track.Complete = false; break; }
                count++;
                if (!track.Add(header.Frames / (double)header.Rate, new(at, header.Length, header.Frames))) return;
            }
            at += header.Length;
        }
        if (!found) { track.Damaged("no MP3 frame found"); return; }
        Finish(declared, count, padding, track);
        track.Trim(track.Priming / (double)track.SampleRate);
    }

    /// <summary>
    /// The end of what one encoder wrote. When it wrote as many frames as it says, the padding can be cut off. Zero stands there when the
    /// encoder was killed, and a wrong number when somebody put files together without looking.
    /// </summary>
    private static void Finish(long declared, long count, int padding, Track track)
    {
        if (declared > count) track.Complete = false;
        if (count == 0 || (declared >= 0 && declared != count)) return;
        track.CutEnd(padding);
        track.Trim(padding / (double)track.SampleRate);
    }

    /// <summary>The Xing, Info or VBRI frame, which holds no sound but says how many frames follow and how much padding the encoder added.</summary>
    private static bool ReadInfoFrame(ReadOnlySpan<byte> frame, Header header, out long declared, out int before, out int after)
    {
        (declared, before, after) = (-1, 0, 0);
        frame = frame[..Math.Min(frame.Length, header.Length)];
        if (frame.Length >= 54 && frame[36..].StartsWith("VBRI"u8))
        {
            declared = BinaryPrimitives.ReadUInt32BigEndian(frame[50..]);
            return true;
        }
        var at = 4 + header.SideInfo;
        if (frame.Length < at + 8 || !(frame[at..].StartsWith("Xing"u8) || frame[at..].StartsWith("Info"u8))) return false;
        var fields = frame[at + 7];
        at += 8;
        if ((fields & 1) != 0 && frame.Length >= at + 4) declared = BinaryPrimitives.ReadUInt32BigEndian(frame[at..]);
        at += ((fields & 1) != 0 ? 4 : 0) + ((fields & 2) != 0 ? 4 : 0) + ((fields & 4) != 0 ? 100 : 0) + ((fields & 8) != 0 ? 4 : 0);
        if (at + 24 > frame.Length || !(frame[at..].StartsWith("LAME"u8) || frame[at..].StartsWith("Lav"u8))) return true;
        (before, after) = (frame[at + 21] << 4 | frame[at + 22] >> 4, (frame[at + 22] & 15) << 8 | frame[at + 23]);
        if (before + after > 0) (before, after) = (before + DecoderDelay, Math.Max(0, after - DecoderDelay));
        return true;
    }

    private static bool ReadHeader(ReadOnlySpan<byte> data, out Header header)
    {
        header = default;
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0) return false;
        var version = data[1] >> 3 & 3;                       // 3 is MPEG-1, 2 is MPEG-2, 0 is MPEG-2.5
        var (bitrate, rate) = (data[2] >> 4, data[2] >> 2 & 3);
        if (version == 1 || (data[1] >> 1 & 3) != 1 || bitrate is 0 or 15 || rate == 3 || (data[3] & 3) == 2) return false;
        var hertz = (rate switch { 0 => 44_100, 1 => 48_000, _ => 32_000 }) >> (version switch { 3 => 0, 2 => 1, _ => 2 });
        var bits = (version == 3 ? Mpeg1Rates : Mpeg2Rates)[bitrate] * 1000;
        var frames = version == 3 ? 1152 : 576;
        var mono = data[3] >> 6 == 3;
        header = new(frames / 8 * bits / hertz + (data[2] >> 1 & 1), frames, hertz, mono ? 1 : 2, version == 3 ? mono ? 17 : 32 : mono ? 9 : 17);
        return true;
    }
}
