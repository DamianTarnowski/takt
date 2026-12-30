using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>Ogg pages (RFC 3533) with Opus, Vorbis or FLAC. Opus is measured packet by packet, the other two by the positions the pages carry.</summary>
internal static class Ogg
{
    private static readonly uint[] Checksums = MakeChecksums();

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        Link? link = null;
        var known = false;   // the first audio stream decides about codec, rate and channels
        var ended = false;
        var broken = 0;
        // Every turn moves forward by at least one byte.
        for (var at = 0; at < data.Length;)
        {
            var rest = data[at..];
            if (!rest.StartsWith("OggS"u8))
            {
                track.Complete = false;
                var next = rest[1..].IndexOf("OggS"u8);
                if (next < 0) break;
                at += 1 + next;
                continue;
            }
            if (rest.Length < 27 || rest.Length < 27 + rest[26]) { track.Complete = false; break; }
            var laces = rest.Slice(27, rest[26]);
            var body = 0;
            foreach (var lace in laces) body += lace;
            var size = 27 + laces.Length + body;
            if (size > rest.Length) { track.Complete = false; break; }
            var page = rest[..size];
            if (Checksum(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))
            {
                // The size may be what is wrong, so the next page can lie inside this one. Looked for only a few times: pages that overlap
                // on purpose would make us sum the same bytes over and over.
                track.Complete = false;
                var inside = ++broken < 100 ? page[4..].IndexOf("OggS"u8) : -1;
                at += inside < 0 ? size : 4 + inside;
                continue;
            }
            at += size;

            var (first, last) = ((page[5] & 2) != 0, (page[5] & 4) != 0);
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
            if (first)
            {
                if (link is { Audio: false }) continue; // another stream beside the one we follow, for example video
                var start = Start(page[(27 + laces.Length)..], serial, track, known);
                if (start is null) continue;
                if (link is not null && !Finish(link, track, ended)) return;
                (link, known, ended) = (start, true, false);
                continue;
            }
            if (link is null || link.Serial != serial) continue;
            var number = BinaryPrimitives.ReadUInt32LittleEndian(page[18..]);
            if (number != link.NextPage) track.Complete = false;
            link.NextPage = number + 1;
            if (!Count(page, laces, link, track)) return;
            ended |= last;
        }
        if (link is not null) Finish(link, track, ended);
        else if (track.Verdict == Verdict.Fine) track.Unsupported("no Opus, Vorbis or FLAC stream");
    }

    /// <summary>One logical stream. Files put together from several recordings have several, one after another.</summary>
    private sealed class Link(uint serial, RecordingCodec codec, int rate, int preSkip, int headers)
    {
        public uint Serial { get; } = serial;
        public RecordingCodec Codec { get; } = codec;
        public int Rate { get; } = rate;
        public int PreSkip { get; } = preSkip;
        public int Headers { get; set; } = headers;    // header packets still to come
        public uint NextPage { get; set; } = 1;
        public bool Audio { get; set; }
        public int Open { get; set; }                  // frames of a packet that goes on in the next page
        public long Counted { get; set; }
        public long Begin { get; set; } = -1;          // position before the first packet; a file cut out of a stream does not start at zero
        public long End { get; set; } = -1;
    }

    private static Link? Start(ReadOnlySpan<byte> packet, uint serial, Track track, bool known)
    {
        Link link;
        int channels;
        if (OpusPacket.ReadHead(packet, out channels, out var preSkip)) link = new(serial, RecordingCodec.Opus, OpusPacket.Rate, preSkip, headers: 1);
        else if (packet.Length >= 30 && packet.StartsWith("\u0001vorbis"u8))
        {
            channels = packet[11];
            link = new(serial, RecordingCodec.Vorbis, (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(packet[12..])), 0, headers: 2);
        }
        else if (packet.Length >= 51 && packet.StartsWith("\u007FFLAC"u8) && Flac.ReadStreamInfo(packet[13..], out var info))
        {
            channels = info.Channels;
            link = new(serial, RecordingCodec.Flac, info.Rate, 0, BinaryPrimitives.ReadUInt16BigEndian(packet[7..]));
        }
        else return null;
        if (link.Rate < Wav.LowestRate || channels == 0) return null;
        if (!known) (track.Codec, track.SampleRate, track.Channels) = (link.Codec, link.Rate, channels);
        return link;
    }

    private static bool Count(ReadOnlySpan<byte> page, ReadOnlySpan<byte> laces, Link link, Track track)
    {
        var position = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
        var at = 27 + laces.Length;
        var start = at;
        var going = (page[5] & 1) != 0;                // the first piece belongs to a packet begun earlier
        int frames = 0, packets = 0;
        for (var i = 0; i < laces.Length; i++)
        {
            at += laces[i];
            if (laces[i] == 255) continue;
            if (link.Headers > 0) link.Headers--;
            else
            {
                packets++;
                if (link.Codec == RecordingCodec.Opus) frames += going ? link.Open : OpusPacket.Frames(page[start..at]);
            }
            (going, start, link.Open) = (false, at, 0);
        }
        if (start < at && !going && link.Headers == 0) link.Open = OpusPacket.Frames(page[start..at]);
        if (packets == 0) return true;
        link.Audio = true;
        if (position < 0) track.Complete = false; // a page where a packet ends must say where it is
        if (link.Codec == RecordingCodec.Opus)
        {
            link.Counted += frames;
            if (position >= 0)
            {
                if (link.Begin < 0) link.Begin = Math.Max(0, position - link.Counted);
                link.End = Math.Max(link.End, position);
            }
            return track.Add(frames / (double)OpusPacket.Rate);
        }
        if (position < 0) return true;
        // For Vorbis and FLAC the position is the only cheap measure. The decoder keeps count of what really comes out. A first page that
        // ends later than its packets can reach was cut out of a longer stream.
        if (link.Begin < 0) link.Begin = position > packets * (link.Codec == RecordingCodec.Vorbis ? 4096L : 65_535L) ? position : 0;
        link.End = Math.Max(link.End, position);
        var more = link.End - link.Begin - link.Counted;
        link.Counted += more;
        return track.Add(more / (double)link.Rate);
    }

    private static bool Finish(Link link, Track track, bool ended)
    {
        if (!ended) track.Complete = false;
        if (link.Codec == RecordingCodec.Opus && link.Audio)
        {
            var padding = ended && link.End >= 0 ? Math.Max(0, link.Counted - (link.End - link.Begin)) : 0;
            track.Trim(Math.Min(link.Counted, link.PreSkip + padding) / (double)OpusPacket.Rate);
        }
        return track.Verdict == Verdict.Fine;
    }

    public static uint Checksum(ReadOnlySpan<byte> page)
    {
        var sum = 0u;
        for (var i = 0; i < page.Length; i++) sum = sum << 8 ^ Checksums[(sum >> 24) ^ (i is >= 22 and < 26 ? (byte)0 : page[i])];
        return sum;
    }

    private static uint[] MakeChecksums()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256; i++)
        {
            var value = i << 24;
            for (var bit = 0; bit < 8; bit++) value = (value & 0x8000_0000) != 0 ? value << 1 ^ 0x04C1_1DB7 : value << 1;
            table[i] = value;
        }
        return table;
    }
}
