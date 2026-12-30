using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>MPEG audio Layer III, with ID3 tags around it. Every frame is visited, because the length in a header can be missing or wrong.</summary>
internal static class Mp3
{
    private static ReadOnlySpan<short> Mpeg1Rates => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static ReadOnlySpan<short> Mpeg2Rates => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    private readonly record struct Header(int Length, int Frames, int Rate, int Channels, int SideInfo);

    public static bool Matches(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("ID3"u8)) return data.Length >= 10 && data[3] < 0xFF && data[4] < 0xFF;
        // Two bytes of sync are too little to go by, so the next two frames have to be there as well, as far as the data reaches.
        for (int i = 0, at = 0; i < 3; i++)
        {
            if (at + 4 > data.Length || (i > 0 && IsTag(data[at..]))) return i > 0;
            if (!ReadHeader(data[at..], out var header)) return false;
            at += header.Length;
        }
        return true;
    }

    private static bool IsTag(ReadOnlySpan<byte> data) => data.StartsWith("TAG"u8) || data.StartsWith("APETAGEX"u8) || data.StartsWith("LYRICSBEGIN"u8);

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        track.Codec = RecordingCodec.Mp3;
        var at = 0;
        while (data.Length - at >= 10 && data[at..].StartsWith("ID3"u8))
        {
            long tag = 10 + ((data[at + 6] & 127) << 21 | (data[at + 7] & 127) << 14 | (data[at + 8] & 127) << 7 | data[at + 9] & 127) + ((data[at + 5] & 0x10) != 0 ? 10 : 0);
            if (at + tag >= data.Length) { track.Damaged("only a tag is left of it"); return; }
            at += (int)tag;
        }
        var found = false;
        long declared = -1, count = 0;
        double trim = 0;
        while (at + 4 <= data.Length)
        {
            var rest = data[at..];
            if (!ReadHeader(rest, out var header) || (!found && !Matches(rest)))
            {
                if (IsTag(rest)) break;
                // Zeros between tag and sound are common. Anything else between frames is a hole.
                if (rest.IndexOfAnyExcept((byte)0) is var zeros and not 0)
                {
                    if (zeros < 0) break;
                    at += zeros;
                    continue;
                }
                if (found) track.Complete = false;
                var next = rest[1..].IndexOf((byte)0xFF);
                if (next < 0) break;
                at += 1 + next;
                continue;
            }
            if (!found)
            {
                (found, track.SampleRate, track.Channels) = (true, header.Rate, header.Channels);
                if (ReadInfoFrame(rest, header, out declared, out trim)) { at += header.Length; continue; }
            }
            if (header.Length > rest.Length) { track.Complete = false; break; }
            count++;
            if (!track.Add(header.Frames / (double)header.Rate)) return;
            at += header.Length;
        }
        if (!found) { track.Damaged("no MP3 frame found"); return; }
        if (declared > count) track.Complete = false;
        track.Trim(trim);
    }

    /// <summary>The Xing or Info frame, which holds no sound but says how many frames follow and how much padding the encoder added.</summary>
    private static bool ReadInfoFrame(ReadOnlySpan<byte> frame, Header header, out long declared, out double trim)
    {
        (declared, trim) = (-1, 0);
        var at = 4 + header.SideInfo;
        if (frame.Length < Math.Min(at + 8, header.Length)) return false;
        if (frame.Length < at + 8 || !(frame[at..].StartsWith("Xing"u8) || frame[at..].StartsWith("Info"u8))) return false;
        var fields = frame[at + 7];
        at += 8;
        if ((fields & 1) != 0 && frame.Length >= at + 4) declared = BinaryPrimitives.ReadUInt32BigEndian(frame[at..]);
        at += ((fields & 1) != 0 ? 4 : 0) + ((fields & 2) != 0 ? 4 : 0) + ((fields & 4) != 0 ? 100 : 0) + ((fields & 8) != 0 ? 4 : 0);
        if (at + 24 <= Math.Min(frame.Length, header.Length) && (frame[at..].StartsWith("LAME"u8) || frame[at..].StartsWith("Lav"u8)))
            trim = ((frame[at + 21] << 4 | frame[at + 22] >> 4) + ((frame[at + 22] & 15) << 8 | frame[at + 23])) / (double)header.Rate;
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
