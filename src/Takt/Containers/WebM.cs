using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>
/// WebM and Matroska (RFC 8794, RFC 9559) with Opus. Browsers write it live: no length, no index and clusters of unknown size. So the file
/// is walked flat, entering the few elements that matter and stepping over the rest.
/// </summary>
internal static class WebM
{
    private const uint Segment = 0x18538067, Tracks = 0x1654AE6B, TrackEntry = 0xAE, Cluster = 0x1F43B675, BlockGroup = 0xA0, Block = 0xA1,
        SimpleBlock = 0xA3, DiscardPadding = 0x75A2;

    private sealed class Entry
    {
        public long Number, Kind;
        public string Codec = "";
        public byte[] Setup = [];
        public bool Encoded, Off;
    }

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        Entry? chosen = null, spare = null;
        var preSkip = 0;
        // Every turn moves forward by the two bytes or more that an element header takes.
        for (var at = 0; at < data.Length;)
        {
            if (!ReadElement(data[at..], out var id, out var header, out var size))
            {
                track.Complete = false;
                at++; // what is broken may be a cluster itself
                if (!FindCluster(data, ref at)) break;
                continue;
            }
            at += header;
            var left = data.Length - at;
            if (id is Segment or Tracks or Cluster)
            {
                if (size > left) track.Complete = false;
                if (id == Cluster && chosen is null && spare is not null && !Choose(spare)) return; // all are switched off, so the first it is
                continue;
            }
            if (size < 0 || size > left)
            {
                track.Complete = false;
                if (FindCluster(data, ref at)) continue; // of unknown size may be only what was entered above, so this is damage
                if (id != BlockGroup) break;
                size = left;
            }
            var body = data.Slice(at, (int)size);
            if (id == TrackEntry && chosen is null && ReadTrack(body) is { Kind: 2 } entry)
            {
                if (entry.Off) spare ??= entry;
                else if (!Choose(entry)) return;
            }
            else if (id == SimpleBlock && chosen is not null)
            {
                if (!ReadBlock(body, at, chosen.Number, track)) return;
            }
            else if (id == BlockGroup && chosen is not null)
            {
                if (!ReadGroup(body, at, chosen.Number, track)) return;
            }
            at += (int)size;
        }
        if (chosen is null) track.Unsupported("no sound in it");
        else track.Trim(preSkip / (double)OpusPacket.Rate);

        // The first sound that is switched on is what players play. When we cannot read it, another one behind it can be a comment or another language.
        bool Choose(Entry entry)
        {
            if (entry.Encoded || entry.Codec != "A_OPUS") track.Unsupported(entry.Encoded ? "encrypted or packed sound" : $"the codec {entry.Codec}");
            else if (!OpusPacket.ReadHead(entry.Setup, out var channels, out preSkip)) track.Damaged("the Opus header makes no sense");
            else (chosen, track.Codec, track.SampleRate, track.Channels, track.Setup) = (entry, RecordingCodec.Opus, OpusPacket.Rate, channels, entry.Setup);
            return chosen is not null;
        }
    }

    /// <summary>After damage the next cluster is the first place where we know again what we read.</summary>
    private static bool FindCluster(ReadOnlySpan<byte> data, ref int at)
    {
        var next = data[at..].IndexOf((ReadOnlySpan<byte>)[0x1F, 0x43, 0xB6, 0x75]);
        if (next < 0) return false;
        at += next;
        return true;
    }

    private static bool ReadElement(ReadOnlySpan<byte> data, out uint id, out int header, out long size)
    {
        (id, header, size) = (0, 0, -1);
        if (data.IsEmpty) return false;
        var idLength = byte.LeadingZeroCount(data[0]) + 1;
        if (idLength > 4 || data.Length <= idLength) return false;
        for (var i = 0; i < idLength; i++) id = id << 8 | data[i];
        if (!ReadNumber(data[idLength..], out size, out var sizeLength)) return false;
        header = idLength + sizeLength;
        return true;
    }

    /// <summary>A number whose first byte tells its length. All ones mean "unknown" and give -1.</summary>
    private static bool ReadNumber(ReadOnlySpan<byte> data, out long value, out int length)
    {
        (value, length) = (0, 0);
        if (data.IsEmpty || data[0] == 0) return false;
        length = byte.LeadingZeroCount(data[0]) + 1;
        if (data.Length < length) return false;
        value = data[0] & (0xFF >> length);
        for (var i = 1; i < length; i++) value = value << 8 | data[i];
        if (value == (1L << 7 * length) - 1) value = -1;
        return true;
    }

    private static Entry ReadTrack(ReadOnlySpan<byte> body)
    {
        var entry = new Entry();
        for (var at = 0; at < body.Length;)
        {
            if (!ReadElement(body[at..], out var id, out var header, out var size) || size < 0 || size > body.Length - at - header) break;
            var value = body.Slice(at + header, (int)size);
            switch (id)
            {
                case 0xD7: entry.Number = ReadUnsigned(value); break;
                case 0x83: entry.Kind = ReadUnsigned(value); break;
                case 0xB9: entry.Off = size > 0 && ReadUnsigned(value) == 0; break; // an empty element means the default, which is "on"
                case 0x86 when size <= 64: entry.Codec = System.Text.Encoding.ASCII.GetString(value).TrimEnd('\0'); break;
                case 0x63A2 when size <= 4096: entry.Setup = value.ToArray(); break;
                case 0x6D80: entry.Encoded = true; break;
            }
            at += header + (int)size;
        }
        return entry;
    }

    /// <summary>A block with something said about it: here, how much of its end not to play. The two come in any order.</summary>
    private static bool ReadGroup(ReadOnlySpan<byte> group, int offset, long wanted, Track track)
    {
        var before = track.Seconds;
        long padding = 0;
        for (var at = 0; at < group.Length;)
        {
            if (!ReadElement(group[at..], out var id, out var header, out var size) || size < 0 || size > group.Length - at - header) { track.Complete = false; break; }
            var body = group.Slice(at + header, (int)size);
            if (id == Block && !ReadBlock(body, offset + at + header, wanted, track)) return false;
            if (id == DiscardPadding && size <= 8) padding = ReadSigned(body);
            at += header + (int)size;
        }
        if (padding > 0 && track.Seconds > before) track.DropEnd(padding / 1e9);
        return true;
    }

    private static bool ReadBlock(ReadOnlySpan<byte> block, int offset, long wanted, Track track)
    {
        if (!ReadNumber(block, out var number, out var at) || block.Length < at + 3) { track.Complete = false; return true; }
        if (number != wanted) return true;
        var lacing = block[at + 2] >> 1 & 3;
        at += 3;
        if (lacing == 0) return AddPacket(block[at..], offset + at, track);

        // Several packets in one block: their count, then all sizes but the last.
        if (at >= block.Length) { track.Complete = false; return true; }
        var count = block[at++] + 1;
        if (count > block.Length - at) { track.Complete = false; return true; } // no packet is empty
        Span<int> sizes = stackalloc int[256];
        long sum = 0;
        for (var i = 0; i < count - 1; i++)
        {
            long size = 0;
            if (lacing == 1)
            {
                byte piece;
                do
                {
                    if (at >= block.Length) { track.Complete = false; return true; }
                    size += piece = block[at++];
                } while (piece == 255);
            }
            else if (lacing == 3)
            {
                if (at >= block.Length || !ReadNumber(block[at..], out size, out var length)) { track.Complete = false; return true; }
                if (size < 0) size = (1L << 7 * length) - 1; // all ones are an ordinary number here
                if (i > 0) size += sizes[i - 1] - ((1L << 7 * length - 1) - 1);
                at += length;
            }
            else size = (block.Length - at) / count;
            if (size < 0 || size > block.Length) { track.Complete = false; return true; }
            sum += sizes[i] = (int)size;
        }
        if (sum > block.Length - at) { track.Complete = false; return true; }
        sizes[count - 1] = block.Length - at - (int)sum;
        for (var i = 0; i < count; i++)
        {
            if (!AddPacket(block.Slice(at, sizes[i]), offset + at, track)) return false;
            at += sizes[i];
        }
        return true;
    }

    private static bool AddPacket(ReadOnlySpan<byte> packet, int offset, Track track)
    {
        var frames = OpusPacket.Frames(packet);
        if (frames > 0) return track.Add(frames / (double)OpusPacket.Rate, new(offset, packet.Length, frames));
        track.Complete = false;
        return true;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> value)
    {
        long result = 0;
        foreach (var part in value.Length > 8 ? [] : value) result = result << 8 | part;
        return result;
    }

    private static long ReadSigned(ReadOnlySpan<byte> value) => value.IsEmpty ? 0 : ReadUnsigned(value) << 64 - 8 * value.Length >> 64 - 8 * value.Length;
}
