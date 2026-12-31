using System.Buffers.Binary;

namespace Takt.Containers;

/// <summary>
/// Ogg pages (RFC 3533) with Opus, Vorbis or FLAC. Opus is measured packet by packet, the other two by the positions the pages carry,
/// and those two the decoder reads by itself.
/// </summary>
internal static class Ogg
{
    private static readonly uint[] Checksums = MakeChecksums();

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        Link? link = null;
        var known = false;   // the first stream with sound in it decides about codec, rate and channels
        var bits = 0;        // and for FLAC about the bits of a sample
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
            var page = rest[..Math.Min(size, rest.Length)];
            if (size > rest.Length || Checksum(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))
            {
                // The size may be what is wrong, so the next page can lie inside this one. Looked for only a few times: pages that overlap
                // on purpose would make us sum the same bytes over and over.
                track.Complete = false;
                var inside = ++broken < 100 ? page[4..].IndexOf("OggS"u8) : -1;
                if (inside < 0 && size > rest.Length) break;
                at += inside < 0 ? size : 4 + inside;
                continue;
            }
            var place = at;
            at += size;

            var (first, last) = ((page[5] & 2) != 0, (page[5] & 4) != 0);
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
            if (first)
            {
                if (link is { Audio: false, NextPage: 1 }) continue; // another stream beside the one we follow, for example video
                var head = page[(27 + laces.Length)..];
                var start = Start(head, serial, out var channels);
                if (start is null) continue;
                if (link is not null) Finish(link, track, ended);
                known |= link is { Audio: true };
                (link, ended) = (start, false);
                if (!known)
                {
                    (track.Codec, track.SampleRate, track.Channels, bits) = (link.Codec, link.Rate, channels, link.Bits);
                    if (link.Codec == RecordingCodec.Opus) track.Setup = head.ToArray();
                }
                // The decoder of Vorbis and FLAC reads the file by itself and ends where one of these changes.
                else if (link.Codec != track.Codec || (link.Codec == RecordingCodec.Opus ? !GoOn(head.ToArray(), track) : (channels, link.Rate, link.Bits) != (track.Channels, track.SampleRate, bits)))
                {
                    (link, track.Complete) = (null, false); // sound of another kind, which does not fit in one recording
                }
                continue;
            }
            if (link is null || link.Serial != serial) continue;
            var number = BinaryPrimitives.ReadUInt32LittleEndian(page[18..]);
            if (number != link.NextPage) (track.Complete, link.Open) = (false, 0);
            link.NextPage = number + 1;
            if (!Count(page, place, laces, link, track)) return;
            ended |= last;
        }
        if (link is not null) Finish(link, track, ended);
        else if (!known) track.Unsupported("no Opus, Vorbis or FLAC stream");
    }

    /// <summary>One logical stream. Files put together from several recordings have several, one after another.</summary>
    private sealed class Link(uint serial, RecordingCodec codec, int rate, int preSkip, int headers)
    {
        public uint Serial { get; } = serial;
        public RecordingCodec Codec { get; } = codec;
        public int Rate { get; } = rate;
        public int PreSkip { get; } = preSkip;
        public int Headers { get; set; } = headers;    // header packets still to come
        public int Bits { get; init; }                 // of a sample, for FLAC
        public int Longest { get; init; }              // frames that a packet can hold, for Vorbis and FLAC
        public uint NextPage { get; set; } = 1;
        public bool Audio { get; set; }
        public int Open { get; set; }                  // frames of a packet that goes on in the next page, -1 for a header
        public MemoryStream Begun { get; } = new();    // and its bytes so far
        public long Counted { get; set; }
        public int LastPage { get; set; }              // frames that end in the last page
        public long Begin { get; set; } = -1;          // position before the first packet; a file cut out of a stream does not start at zero
        public long End { get; set; } = -1;
    }

    private static Link? Start(ReadOnlySpan<byte> packet, uint serial, out int channels)
    {
        Link link;
        if (OpusPacket.ReadHead(packet, out channels, out var preSkip)) link = new(serial, RecordingCodec.Opus, OpusPacket.Rate, preSkip, headers: 1);
        else if (packet.Length >= 30 && packet.StartsWith("\u0001vorbis"u8))
        {
            channels = packet[11];
            link = new(serial, RecordingCodec.Vorbis, (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(packet[12..])), 0, headers: 2) { Longest = Math.Min(4096, (1 << (packet[28] >> 4)) / 2) };
        }
        else if (packet.Length >= 51 && packet.StartsWith("\u007FFLAC"u8) && Flac.ReadStreamInfo(packet[13..], out var info))
        {
            channels = info.Channels;
            link = new(serial, RecordingCodec.Flac, info.Rate, 0, BinaryPrimitives.ReadUInt16BigEndian(packet[7..])) { Bits = info.Bits, Longest = 65_535 };
        }
        else return null;
        return link.Rate < Wav.LowestRate || channels == 0 ? null : link;
    }

    /// <summary>
    /// Another Opus stream after the first. Any decoder takes mono and stereo packets alike, so when one of them is in stereo, all are read
    /// as stereo. With more channels than two the number has to be the same.
    /// </summary>
    private static bool GoOn(byte[] head, Track track)
    {
        if ((head[18] | track.Setup[18]) == 0)
        {
            if (head[9] > track.Setup[9])
            {
                // Happens once at most, because there are no more than two.
                (track.Setup[9], track.Channels) = (head[9], head[9]);
                foreach (var packet in track.Packets)
                    if (packet.Header && track.Joined.GetBuffer().AsSpan(packet.Offset, packet.Length) is var other && other.StartsWith("OpusHead"u8)) other[9] = head[9];
            }
            head[9] = track.Setup[9];
        }
        if (head[9] != track.Setup[9]) return false;
        if (!track.KeepsPackets) return true;
        track.Packets.Add(track.Join(head, 0, header: true));
        track.Packets.Add(track.Join(Codecs.NoTags, 0, header: true));
        return true;
    }

    private static bool Count(ReadOnlySpan<byte> page, int place, ReadOnlySpan<byte> laces, Link link, Track track)
    {
        var position = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
        var at = 27 + laces.Length;
        var start = at;
        var going = (page[5] & 1) != 0;                // the first piece belongs to a packet begun earlier
        int frames = 0, packets = 0;
        var known = link.Codec == RecordingCodec.Flac; // whether every packet said how long it is
        for (var i = 0; i < laces.Length; i++)
        {
            at += laces[i];
            if (laces[i] == 255) continue;
            if (link.Headers > 0) link.Headers--;
            else if (link.Codec == RecordingCodec.Flac && (going ? link.Open < 0 : IsHeader(page[start..at]))) { } // their number may be left open
            else
            {
                packets++;
                if (link.Codec == RecordingCodec.Opus)
                {
                    var length = going ? link.Open : OpusPacket.Frames(page[start..at]);
                    var packet = new Packet(place + start, at - start, length);
                    if (length == 0) track.Complete = false;
                    else if (going && track.KeepsPackets)
                    {
                        link.Begun.Write(page[start..at]);
                        packet = track.Join(link.Begun.GetBuffer().AsSpan(0, (int)link.Begun.Length), length);
                    }
                    if (length > 0 && !track.Add(length / (double)OpusPacket.Rate, packet)) return false;
                    frames += length;
                }
                else if (known && link.Begin < 0)
                {
                    var length = going ? link.Open : Flac.Frames(page[start..at], track.Channels);
                    known = length > 0;
                    frames += length;
                }
            }
            (going, start, link.Open) = (false, at, 0);
        }
        if (start < at && link.Headers == 0 && link.Codec == RecordingCodec.Opus)
        {
            if (!going) (link.Open, link.Begun.Position) = (OpusPacket.Frames(page[start..at]), 0);
            if (!going) link.Begun.SetLength(0);
            if (link.Open > 0 && track.KeepsPackets) link.Begun.Write(page[start..at]);
        }
        else if (start < at && link.Headers == 0 && !going && known) link.Open = IsHeader(page[start..at]) ? -1 : Flac.Frames(page[start..at], track.Channels);
        if (packets == 0) return true;
        link.Audio = true;
        if (position < 0) track.Complete = false; // a page where a packet ends must say where it is
        if (link.Codec == RecordingCodec.Opus)
        {
            link.Counted += frames;
            link.LastPage = frames;
            if (position >= 0)
            {
                if (link.Begin < 0) link.Begin = Math.Max(0, position - link.Counted);
                link.End = Math.Max(link.End, position);
            }
            return true;
        }
        if (position < 0) return true;
        // For Vorbis and FLAC the position is the only cheap measure. The decoder keeps count of what really comes out. A first page that
        // ends later than its packets can reach was cut out of a longer stream. Packets of FLAC say how long they are, those of Vorbis do not.
        if (link.Begin < 0) link.Begin = known ? Math.Max(0, position - frames) : position > packets * (long)link.Longest ? position : 0;
        link.End = Math.Max(link.End, position);
        var more = link.End - link.Begin - link.Counted;
        link.Counted += more;
        return track.Add(more / (double)link.Rate);
    }

    /// <summary>Every packet of FLAC with sound begins with this byte and no header does (RFC 9639, section 10.1).</summary>
    private static bool IsHeader(ReadOnlySpan<byte> packet) => packet.Length > 0 && packet[0] != 0xFF;

    private static void Finish(Link link, Track track, bool ended)
    {
        if (!ended) track.Complete = false;
        if (link.Codec != RecordingCodec.Opus || !link.Audio) return;
        // The last position can cut off a part of the last page (RFC 7845, section 4.4). One that would cut more is wrong.
        var padding = ended && link.End >= 0 ? Math.Max(0, link.Counted - (link.End - link.Begin)) : 0;
        if (padding > link.LastPage) padding = 0;
        track.CutEnd(padding);
        track.Trim(Math.Min(link.Counted, link.PreSkip + padding) / (double)OpusPacket.Rate);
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
