using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>
/// Native FLAC (RFC 9639). A block does not say how many bytes it has, so it ends where another one begins and the checksum of 16 bits is
/// right. A block whose checksum is wrong is left out.
/// </summary>
internal static class Flac
{
    private static readonly ushort[] Checksums = MakeChecksums();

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

    /// <summary>A block that begins somewhere, and the checksum of what came since.</summary>
    private struct Block
    {
        public int Start, Size;    // where it lies and how many frames it holds
        public long Number, Next;  // its own number and the one that should follow
        public ushort Sum;         // zero after the last byte of a whole block, because that is how the checksum works
    }

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        track.Codec = RecordingCodec.Flac;
        var at = (int)Mp3.TagsEnd(data) + 4;
        if (!ReadStreamInfo(data[at..], out var info)) { track.Damaged("the stream header makes no sense"); return; }
        (track.SampleRate, track.Channels) = (info.Rate, info.Channels);
        track.Setup = MakeHeader(data.Slice(at + 4, 34));
        for (var last = false; !last;)
        {
            if (at + 4 > data.Length) { track.Damaged("the headers are cut"); return; }
            last = (data[at] & 0x80) != 0;
            at += 4 + (data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3]);
        }
        var end = data.Length;
        // An ID3v1 tag may follow. The same three letters can also be sound, so it is one only when a whole block ends there.
        var tag = end - at >= 128 && data[^128..].StartsWith("TAG"u8) ? end - 128 : -1;
        long frames = 0, expected = -1;
        // The block that must be there, and another beginning seen since. When the first turns out to be broken, the second takes its place.
        Block block = default, doubt = default;
        var (open, doubted) = (false, false);
        for (; at <= end; at++)
        {
            if (at == tag && open && (block.Sum == 0 || (doubted && doubt.Sum == 0))) end = tag;
            if (at == end || (data[at] == 0xFF && ReadBlock(data[at..end], info.Channels, out _, out _, out _)))
            {
                var whole = open && block.Sum == 0;
                if (whole || (doubted && doubt.Sum == 0))
                {
                    var found = whole ? block : doubt;
                    if (!whole || (found.Number != expected && expected >= 0) || (expected < 0 && found.Number != 0)) track.Complete = false;
                    expected = found.Next;
                    frames += found.Size;
                    if (!track.Add(found.Size / (double)info.Rate, new(found.Start, at - found.Start, found.Size))) return;
                    (open, doubted) = (false, false);
                }
                if (at == end) break;
                ReadBlock(data[at..end], info.Channels, out var number, out var size, out var variable);
                var begun = new Block { Start = at, Size = size, Number = number, Next = number + (variable ? size : 1) };
                if (open) (doubt, doubted) = (begun, true);
                else (block, open) = (begun, true);
            }
            if (open) block.Sum = (ushort)(block.Sum << 8 ^ Checksums[block.Sum >> 8 ^ data[at]]);
            if (doubted) doubt.Sum = (ushort)(doubt.Sum << 8 ^ Checksums[doubt.Sum >> 8 ^ data[at]]);
        }
        if (open || (info.Total > 0 && frames < info.Total)) track.Complete = false;
    }

    /// <summary>The first packet of a FLAC stream in Ogg (RFC 9639, section 10.1), with the total length unknown, because we count it ourselves.</summary>
    private static byte[] MakeHeader(ReadOnlySpan<byte> info)
    {
        byte[] header = [0x7F, .. "FLAC"u8, 1, 0, 0, 0, .. "fLaC"u8, 0x80, 0, 0, 34, .. info];
        header[17 + 13] &= 0xF0;
        header.AsSpan(17 + 14, 4).Clear();
        return header;
    }

    private static ushort[] MakeChecksums()
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var value = i << 8;
            for (var bit = 0; bit < 8; bit++) value = (value & 0x8000) != 0 ? value << 1 ^ 0x8005 : value << 1;
            table[i] = (ushort)value;
        }
        return table;
    }

    /// <summary>How many frames the block that begins here holds, or zero when there is none.</summary>
    public static int Frames(ReadOnlySpan<byte> block, int channels) => ReadBlock(block, channels, out _, out var size, out _) ? size : 0;

    private static bool ReadBlock(ReadOnlySpan<byte> data, int channels, out long number, out int size, out bool variable)
    {
        (number, size, variable) = (0, 0, false);
        if (data.Length < 6 || (data[1] & 0xFE) != 0xF8) return false;
        variable = (data[1] & 1) != 0;
        var (sizeCode, rateCode) = (data[2] >> 4, data[2] & 15);
        var (channelCode, bitsCode) = (data[3] >> 4, data[3] >> 1 & 7);
        if (sizeCode == 0 || rateCode == 15 || channelCode > 10 || bitsCode == 3 || (data[3] & 1) != 0) return false;
        if ((channelCode < 8 ? channelCode + 1 : 2) != channels) return false;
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
