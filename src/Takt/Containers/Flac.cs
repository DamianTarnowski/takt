using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>Native FLAC (RFC 9639). A silent block of a dozen bytes can hold over a second, so the blocks are counted, not believed.</summary>
internal static class Flac
{
    public readonly record struct StreamInfo(int Rate, int Channels, int Bits, long Total);

    /// <summary>Reads a STREAMINFO block with its four bytes of block header.</summary>
    public static bool ReadStreamInfo(ReadOnlySpan<byte> block, out StreamInfo info)
    {
        info = default;
        if (block.Length < 38 || (block[0] & 0x7F) != 0) return false;
        var packed = BinaryPrimitives.ReadUInt64BigEndian(block[14..]);
        info = new((int)(packed >> 44), (int)(packed >> 41 & 7) + 1, (int)(packed >> 36 & 31) + 1, (long)(packed & 0xF_FFFF_FFFF));
        return info.Rate >= Wav.LowestRate;
    }

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        track.Codec = RecordingCodec.Flac;
        if (!ReadStreamInfo(data[4..], out var info)) { track.Damaged("the stream header makes no sense"); return; }
        (track.SampleRate, track.Channels) = (info.Rate, info.Channels);
        var at = 4;
        for (var last = false; !last;)
        {
            if (at + 4 > data.Length) { track.Damaged("the headers are cut"); return; }
            last = (data[at] & 0x80) != 0;
            at += 4 + (data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3]);
        }
        long frames = 0, expected = -1;
        var (fixedSize, mode) = (0, false);
        while (at + 6 <= data.Length)
        {
            var next = data[at..].IndexOf((byte)0xFF);
            if (next < 0) break;
            at += next;
            if (!ReadBlock(data[at..], info, out var number, out var size, out var variable)) { at++; continue; }
            // Compressed sound can look like a header. A real one carries the number that comes next
            // and, after the first one, the same way of numbering and no more samples than the others of a fixed size.
            if (expected >= 0 && (variable != mode || (!variable && size > fixedSize))) { at++; continue; }
            var due = variable ? frames : expected < 0 ? 0 : expected;
            if (number < due || number > due + (variable ? 1 << 24 : 1000)) { at++; continue; }
            if (number != due) track.Complete = false;
            if (expected < 0) (fixedSize, mode) = (size, variable);
            expected = number + 1;
            frames += size;
            if (!track.Add(size / (double)info.Rate)) return;
            at += 6;
        }
        if (info.Total > 0 && frames < info.Total) track.Complete = false;
    }

    private static bool ReadBlock(ReadOnlySpan<byte> data, StreamInfo info, out long number, out int size, out bool variable)
    {
        (number, size, variable) = (0, 0, false);
        if (data.Length < 6 || (data[1] & 0xFE) != 0xF8) return false;
        variable = (data[1] & 1) != 0;
        var (sizeCode, rateCode) = (data[2] >> 4, data[2] & 15);
        var (channelCode, bitsCode) = (data[3] >> 4, data[3] >> 1 & 7);
        if (sizeCode == 0 || rateCode == 15 || channelCode > 10 || bitsCode == 3 || (data[3] & 1) != 0) return false;
        if ((channelCode < 8 ? channelCode + 1 : 2) != info.Channels) return false;
        // The number is written like a UTF-8 character of up to seven bytes.
        var at = 4;
        int first = data[at++];
        var more = first < 0x80 ? 0 : byte.LeadingZeroCount((byte)~first) - 1;
        if (first >= 0x80 && more is < 1 or > 6) return false;
        number = more == 0 ? first : first & (0x3F >> more);
        if (data.Length < at + more + 5) return false;
        for (; more > 0; more--)
        {
            if ((data[at] & 0xC0) != 0x80) return false;
            number = number << 6 | (uint)(data[at++] & 0x3F);
        }
        size = sizeCode switch
        {
            1 => 192,
            <= 5 => 576 << (sizeCode - 2),
            6 => data[at++] + 1,
            7 => (data[at++] << 8 | data[at++]) + 1,
            _ => 256 << (sizeCode - 8),
        };
        at += rateCode switch { 12 => 1, 13 or 14 => 2, _ => 0 };
        if (at >= data.Length) return false;
        var sum = 0;
        for (var i = 0; i < at; i++)
        {
            sum ^= data[i];
            for (var bit = 0; bit < 8; bit++) sum = (sum & 0x80) != 0 ? (sum << 1 ^ 0x07) & 0xFF : sum << 1;
        }
        return sum == data[at];
    }
}
