using System.Buffers.Binary;
using System.Buffers.Text;

namespace Takt.Containers;

/// <summary>
/// MP4, M4A and QuickTime (ISO/IEC 14496-12) with AAC or Opus, whole or in fragments. The length comes from the packets themselves, because
/// that is what will be decoded. The time table is asked only whether it agrees, when an edit list says that something was cut out.
/// </summary>
internal static class Mp4
{
    private const int AacFrames = 1024;
    private const int MostBroken = 10_000; // an index may name the same broken packet billions of times
    private const int MostEdits = 10_000;

    private sealed class State
    {
        public int Id;
        public int PacketFrames;       // 0 for Opus, where every packet says it itself
        public int PacketRate;
        public long EditStart = -1, EditLength = -1, Scale, MovieScale;
        public int DefaultSize;
        public bool DefaultOwn = true; // whether the packets of fragments are of the kind that the first description describes
        public int Broken;
        public int Usual = 960;        // frames of the last packet
        public double Missing;         // seconds of the packets that had to be left out, about
        public long Fragment;          // number of the last one
        public bool Alone;             // whether there is no other track, so that every fragment has to be ours
        public bool Skipped;           // whether the numbers of fragments left one out since the last of ours
        public double Behind;          // seconds by which the packets were behind the clock of the file at the last fragment
        public bool Lost;              // whether a fragment is missing or broken, and nobody knows how long it was
        public double Timed;           // how far the packets go by the clock of the file, as long as it says so
        public double Drift;           // the most seconds by which that clock was ahead of the packets or behind them, infinity when it stopped
        public long Count;             // packets named so far
        public string? Problem;        // with the edit list
    }

    /// <summary>Old QuickTime files begin with the sound itself or with an empty box instead of saying what they are.</summary>
    public static bool Matches(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        var name = data[4..8];
        if (name.SequenceEqual("ftyp"u8) || name.SequenceEqual("moov"u8)) return true;
        return BinaryPrimitives.ReadUInt32BigEndian(data) is 0 or 1 or >= 8
            && (name.SequenceEqual("mdat"u8) || name.SequenceEqual("wide"u8) || name.SequenceEqual("free"u8) || name.SequenceEqual("skip"u8));
    }

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        State? state = null;
        var fragments = false;
        for (var at = 0; at < data.Length;)
        {
            if (!ReadBox(data[at..], out var name, out var header, out var size)) { track.Complete = false; break; }
            var cut = size > data.Length - at;
            if (cut) track.Complete = false;
            var body = data.Slice(at + header, (int)Math.Min(size, data.Length - at) - header);
            if (name == "moov"u8.Tag && state is null)
            {
                if (cut) { track.Damaged("the index is cut"); return; }
                state = ReadMovie(body, data, track, out fragments);
                if (state is null || track.Verdict != Verdict.Fine) return;
            }
            else if (name == "moof"u8.Tag && state is not null && !cut)
            {
                fragments = true;
                // Fragments are numbered, so we see when some are lost. A piece of something live may begin with any number, if its clock begins at zero.
                var about = Find(body, "mfhd"u8.Tag);
                var number = about.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(about[4..]) : -1L;
                state.Lost |= number < 0 || (number > state.Fragment + 1 && (state.Fragment > 0 || !BeginsAtZero(body)));
                state.Skipped |= state.Fragment > 0 && number > state.Fragment + 1;
                state.Fragment = number;
                var count = state.Count;
                if (!ReadFragment(body, at, data, state, track)) return;
                state.Lost |= state.Alone && state.Count == count; // a wrong size or name hides the packets
            }
            if (cut) break;
            at += (int)size;
        }
        if (state is null) { track.Damaged("the index is missing, as in a recording that was never finished"); return; }
        Finish(state, data, track);
    }

    private static void Finish(State state, ReadOnlySpan<byte> data, Track track)
    {
        if (track.Parts.Count > 0)
        {
            if (IsCertain(state)) ChooseParts(track);
            else track.Unsupported(Uncertain);
            return;
        }
        var wanted = state is { EditStart: > 0, Scale: > 0 } ? state.EditStart / (double)state.Scale : 0;
        var start = wanted;
        if (track.Codec == RecordingCodec.Opus)
        {
            // The pre-skip in the Opus header and the start of the edit list describe the same samples, unless someone cut the beginning off.
            // The decoder knows only the header, whose field ends at 65,535, so what is far before the start is left out as whole packets.
            OpusPacket.ReadHead(track.Setup, out _, out var preSkip);
            start = Math.Max(start, preSkip / (double)OpusPacket.Rate);
            var skip = (long)Math.Round(start * OpusPacket.Rate);
            var gone = 0;
            for (; skip > ushort.MaxValue && gone < track.Packets.Count; gone++) skip -= track.Packets[gone].Frames;
            track.Packets.RemoveRange(0, gone);
            BinaryPrimitives.WriteUInt16LittleEndian(track.Setup.AsSpan(10), (ushort)Math.Min(skip, ushort.MaxValue));
        }
        else track.Priming = (int)Math.Min(int.MaxValue, start * track.SampleRate);
        var played = Math.Max(0, track.Seconds - start);
        if (state is { EditLength: > 0, MovieScale: > 0 })
        {
            var end = (start - wanted < 0.1 ? start : wanted) + state.EditLength / (double)state.MovieScale;
            var all = track.Seconds + state.Missing;
            // What is left out at the end. A few packets are the padding of the encoder, more than that somebody has cut off.
            var cut = all - end;
            if (!IsCertain(state))
            {
                var little = Math.Max(0.1, Math.Max(4.0 * state.Usual / state.PacketRate, end / 100));
                if (state.Lost || Math.Max(cut, state.Timed - end) > little) { track.Unsupported(Uncertain); return; }
                // The clock of a phone may run a little slower than its microphone, and where files were joined a packet may count for less.
                // Then the list ends where the clock ends, within the last packet, and not somewhere before.
                if (state.Timed < all && state.Timed > end - 0.001 && state.Timed - end < state.Usual / (double)state.PacketRate) cut = state.Timed - end;
            }
            if (cut > 0)
            {
                played = Math.Max(0, played - cut);
                track.Frames = (long)Math.Round(played * track.SampleRate);
                // Packets of AAC are left out only whole; the rest is a matter of counting what comes out of the decoder.
                if (track.Codec == RecordingCodec.Opus) track.CutEnd((long)Math.Round(cut * OpusPacket.Rate));
                else track.CutEnd((long)(cut * state.PacketRate / AacFrames) * AacFrames);
            }
        }
        track.Trim(track.Seconds - played);
    }

    private const double Aside = 0.02; // seconds, about a packet
    private const string Uncertain = "an edit list that does not fit the packets, so what was cut out cannot be told";

    /// <summary>
    /// Whether a time in the edit list surely points at the packet we think it does. Not when packets are missing or begin at another time
    /// than the clock of the file says: then something that was cut out could come back.
    /// </summary>
    private static bool IsCertain(State state) => state is { Lost: false, Missing: 0, Drift: < Aside };

    /// <summary>
    /// Several parts of the track one after another, as an editor leaves them that only marks what was cut out. What lies between them
    /// must not come out, because somebody wanted it gone. The decoder drops the pre-skip of Opus by itself.
    /// </summary>
    private static void ChooseParts(Track track)
    {
        double skipped = 0, played = 0;
        if (track.Codec == RecordingCodec.Opus && OpusPacket.ReadHead(track.Setup, out _, out var preSkip)) skipped = preSkip / (double)OpusPacket.Rate;
        for (var i = 0; i < track.Parts.Count; i++)
        {
            var (from, to) = track.Parts[i];
            from = Math.Clamp(from, skipped, Math.Max(skipped, track.Seconds));
            to = Math.Clamp(to, from, Math.Max(from, track.Seconds));
            played += to - from;
            track.Parts[i] = (from - skipped, to - skipped);
        }
        track.Trim(track.Seconds - played);
    }

    /// <summary>A box: four bytes of size, four of name, and the size again in eight when the first is 1. Zero means "to the end".</summary>
    private static bool ReadBox(ReadOnlySpan<byte> data, out uint name, out int header, out long size)
    {
        (name, header, size) = (0, 8, 0);
        if (data.Length < 8) return false;
        size = BinaryPrimitives.ReadUInt32BigEndian(data);
        name = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        if (size == 0) size = data.Length;
        else if (size == 1)
        {
            if (data.Length < 16) return false;
            (header, size) = (16, BinaryPrimitives.ReadInt64BigEndian(data[8..]));
        }
        return size >= header;
    }

    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> boxes, uint wanted)
    {
        for (var at = 0; at < boxes.Length;)
        {
            if (!ReadBox(boxes[at..], out var name, out var header, out var size) || size > boxes.Length - at) break;
            if (name == wanted) return boxes.Slice(at + header, (int)size - header);
            at += (int)size;
        }
        return default;
    }

    private static State? ReadMovie(ReadOnlySpan<byte> movie, ReadOnlySpan<byte> data, Track track, out bool fragments)
    {
        var extends = Find(movie, "mvex"u8.Tag);
        var movieScale = ReadScale(Find(movie, "mvhd"u8.Tag)); // looked up once, because there may be a million tracks
        fragments = !extends.IsEmpty;
        var box = FindSound(movie, 0);
        if (box.IsEmpty) { track.Unsupported("no sound in it"); return null; }
        var state = new State { MovieScale = movieScale, Alone = movie.Count("trak"u8) == 1 };
        if (ReadTrack(box, state, track) is { } problem)
        {
            // Another sound can be a comment or another language. Only when the file says that it is the same in a simpler codec, we may take it.
            var same = Find(Find(box, "tref"u8.Tag), "fall"u8.Tag);
            box = same.Length >= 4 ? FindSound(movie, BinaryPrimitives.ReadInt32BigEndian(same)) : default;
            if (box.IsEmpty || ReadTrack(box, state, track) is not null) { track.Unsupported(problem); return null; }
        }
        var edits = Find(box, "edts"u8.Tag);
        if (!edits.IsEmpty || HidesEdits(movie, box)) ReadEdits(Find(edits, "elst"u8.Tag), state, track);
        if (state.Problem is not null) { track.Unsupported(state.Problem); return null; }
        if (state.EditStart < 0) ReadGapless(Find(movie, "udta"u8.Tag), state);
        ReadDefaults(extends, state);
        ReadTable(SampleTable(box), data, state, track);
        return state;
    }

    /// <summary>The sound track with this number, or for zero the one that players play: the first that is not switched off, else the first.</summary>
    private static ReadOnlySpan<byte> FindSound(ReadOnlySpan<byte> movie, int id)
    {
        ReadOnlySpan<byte> found = default;
        for (var at = 0; at < movie.Length;)
        {
            if (!ReadBox(movie[at..], out var name, out var header, out var size) || size > movie.Length - at) break;
            var box = movie.Slice(at + header, (int)size - header);
            at += (int)size;
            if (name != "trak"u8.Tag) continue;
            var kind = Find(Find(box, "mdia"u8.Tag), "hdlr"u8.Tag);
            if (kind.Length < 12 || !kind[8..12].SequenceEqual("soun"u8)) continue;
            var about = Find(box, "tkhd"u8.Tag);
            // Bit 0 says that the track is on, bit 1 that it belongs to the movie and bit 2 to the preview.
            if (id != 0 ? ReadId(about) == id : about.Length >= 4 && (about[3] & 1) != 0 && (about[3] & 6) != 4) return box;
            if (id == 0 && found.IsEmpty) found = box;
        }
        return found;
    }

    /// <summary>
    /// A wrong size can hide the edit list, and playing everything would be a mistake then. So we look for what must be one, from this
    /// track to the next: the name alone also stands in "Vogelstimmen", so the size has to be right or the name of the outer box before it.
    /// </summary>
    private static bool HidesEdits(ReadOnlySpan<byte> movie, ReadOnlySpan<byte> box)
    {
        if (!movie.Overlaps(box, out var at)) return false;
        var rest = movie[at..];
        for (at = 4; at < rest.Length && rest[at..].IndexOf("trak"u8) is var next and >= 0; at += 4)
        {
            at += next;
            // Also a name of four letters stands in words, but there it has no size before it.
            var size = BinaryPrimitives.ReadUInt32BigEndian(rest[(at - 4)..]);
            if (size is 1 or >= 8 && size <= rest.Length - at + 4) { rest = rest[..at]; break; }
        }
        for (at = 4; at + 12 <= rest.Length; at += 4)
        {
            var next = rest[at..].IndexOf("elst"u8);
            if (next < 0 || (at += next) + 12 > rest.Length) return false;
            long length = BinaryPrimitives.ReadUInt32BigEndian(rest[(at - 4)..]), count = BinaryPrimitives.ReadUInt32BigEndian(rest[(at + 8)..]);
            if (rest[at + 4] <= 1 && count > 0 && length == 16 + count * (rest[at + 4] == 1 ? 20 : 12)) return true;
            if (at >= 8 && rest[(at - 8)..].StartsWith("edts"u8)) return true;
        }
        return false;
    }

    private static ReadOnlySpan<byte> SampleTable(ReadOnlySpan<byte> box) => Find(Find(Find(box, "mdia"u8.Tag), "minf"u8.Tag), "stbl"u8.Tag);

    /// <summary>Null when the codec is one of ours, otherwise what is wrong.</summary>
    private static string? ReadTrack(ReadOnlySpan<byte> box, State state, Track track)
    {
        state.Id = ReadId(Find(box, "tkhd"u8.Tag));
        state.Scale = ReadScale(Find(Find(box, "mdia"u8.Tag), "mdhd"u8.Tag));
        return ReadCodec(Find(SampleTable(box), "stsd"u8.Tag), state, track);
    }

    private static int ReadId(ReadOnlySpan<byte> box)
    {
        var at = box.Length > 0 && box[0] == 1 ? 20 : 12;
        return box.Length >= at + 4 ? BinaryPrimitives.ReadInt32BigEndian(box[at..]) : 0;
    }

    private static long ReadScale(ReadOnlySpan<byte> box)
    {
        var at = box.Length > 0 && box[0] == 1 ? 20 : 12;
        return box.Length >= at + 4 ? BinaryPrimitives.ReadUInt32BigEndian(box[at..]) : 0;
    }

    /// <summary>What packets in fragments are like when the fragment does not say.</summary>
    private static void ReadDefaults(ReadOnlySpan<byte> extends, State state)
    {
        for (var at = 0; at < extends.Length;)
        {
            if (!ReadBox(extends[at..], out var name, out var header, out var size) || size > extends.Length - at) break;
            var box = extends.Slice(at + header, (int)size - header);
            at += (int)size;
            if (name != "trex"u8.Tag || box.Length < 20 || BinaryPrimitives.ReadInt32BigEndian(box[4..]) != state.Id) continue;
            (state.DefaultOwn, state.DefaultSize) = (BinaryPrimitives.ReadUInt32BigEndian(box[8..]) <= 1, BinaryPrimitives.ReadInt32BigEndian(box[16..]));
            return;
        }
    }

    /// <summary>The edits that play something: where the sound starts in the track and how long it goes on.</summary>
    private static void ReadEdits(ReadOnlySpan<byte> box, State state, Track track)
    {
        if (box.Length < 8 || state.Scale == 0 || state.MovieScale == 0) { state.Problem = "a broken edit list"; return; }
        var wide = box[0] == 1;
        var step = wide ? 20 : 12;
        long count = BinaryPrimitives.ReadUInt32BigEndian(box[4..]);
        var parts = track.Parts;
        for (var at = 8; count > 0 && at + step <= box.Length; at += step, count--)
        {
            var length = wide ? BinaryPrimitives.ReadInt64BigEndian(box[at..]) : BinaryPrimitives.ReadUInt32BigEndian(box[at..]);
            var start = wide ? BinaryPrimitives.ReadInt64BigEndian(box[(at + 8)..]) : BinaryPrimitives.ReadInt32BigEndian(box[(at + 4)..]);
            if (start < 0) continue; // silence before the sound
            if (BinaryPrimitives.ReadInt32BigEndian(box[(at + step - 4)..]) != 0x1_0000) { state.Problem = "an edit list that changes the speed"; return; }
            if (state.EditStart < 0) (state.EditStart, state.EditLength) = (start, length);
            // A length of zero means "to the end" in a file that was still being written.
            var from = start / (double)state.Scale;
            var to = length > 0 ? from + length / (double)state.MovieScale : double.MaxValue;
            // Lengths are rounded to the scale of the movie, so the next part may seem to begin a little before the end of the last one.
            if (parts.Count > 0 && from < parts[^1].To - 1.0 / state.MovieScale) { state.Problem = "an edit list that repeats or reorders the sound"; return; }
            if (parts.Count == MostEdits) { state.Problem = "an edit list that is too long"; return; }
            parts.Add((parts.Count > 0 ? Math.Max(from, parts[^1].To) : from, to));
        }
        if (count > 0) { state.Problem = "a broken edit list"; return; }
        if (parts.Count == 0 && box.Length > 8) { state.Problem = "an edit list that plays nothing"; return; }
        if (parts.Count == 1) parts.Clear(); // the ordinary case, which the decoder can do by itself
    }

    /// <summary>
    /// Apple's encoder writes no edit list. It leaves a comment for iTunes instead: a row of hexadecimal numbers, of which the second is
    /// how many frames to skip at the start and the fourth how many to play.
    /// </summary>
    private static void ReadGapless(ReadOnlySpan<byte> box, State state)
    {
        var at = box.IndexOf("iTunSMPB"u8);
        if (at < 0) return;
        var text = box[(at + 8)..];
        const int Before = 16 + 10, Start = 8, Length = 16; // box, type and language, then " 00000000 "
        if (text.Length < Before + Start + 10 + Length || !text[4..8].SequenceEqual("data"u8)) return;
        if (!Utf8Parser.TryParse(text.Slice(Before, Start), out uint start, out var used, 'x') || used != Start) return;
        if (!Utf8Parser.TryParse(text.Slice(Before + Start + 10, Length), out long length, out used, 'x') || used != Length || length <= 0) return;
        (state.EditStart, state.EditLength, state.MovieScale) = (start, length, state.Scale);
    }

    /// <summary>Null when the codec is one of ours, otherwise what is wrong.</summary>
    private static string? ReadCodec(ReadOnlySpan<byte> box, State state, Track track)
    {
        if (box.Length < 16 || !ReadBox(box[8..], out var name, out var header, out var size) || size > box.Length - 8) return "no codec description";
        var entry = box.Slice(8 + header, (int)size - header);
        if (entry.Length < 28) return "no codec description";
        // QuickTime puts more fields before the boxes, depending on the version. ISO has its own version 1 without them, in a table of version 1.
        var version = BinaryPrimitives.ReadUInt16BigEndian(entry[8..]);
        var boxes = entry[Math.Min(entry.Length, 28 + (version switch { 1 when box[0] == 0 => 16, 2 => 36, _ => 0 }))..];
        if (name == "Opus"u8.Tag)
        {
            var opus = Find(boxes, "dOps"u8.Tag);
            if (opus.Length < 11 || opus[0] != 0 || opus[1] == 0) return "a broken Opus description";
            // The same fields as in OpusHead, with the numbers the other way round.
            var head = new byte[8 + opus.Length];
            "OpusHead"u8.CopyTo(head);
            opus.CopyTo(head.AsSpan(8));
            head[8] = 1;
            head.AsSpan(10, 2).Reverse();
            head.AsSpan(12, 4).Reverse();
            head.AsSpan(16, 2).Reverse();
            if (!OpusPacket.ReadHead(head, out _, out _)) return "an Opus description with too many streams";
            (track.Codec, track.SampleRate, track.Channels, track.Setup, state.PacketRate) = (RecordingCodec.Opus, OpusPacket.Rate, opus[1], head, OpusPacket.Rate);
            return null;
        }
        if (name != "mp4a"u8.Tag) return name == "enca"u8.Tag ? "encrypted sound" : $"the codec {Name(name)}";
        var descriptor = Find(boxes, "esds"u8.Tag);
        if (descriptor.IsEmpty) descriptor = Find(Find(boxes, "wave"u8.Tag), "esds"u8.Tag);
        if (!ReadSetup(descriptor, out var setup)) return "a codec that is not AAC";
        if (!ReadAac(setup, out var rate, out var output, out var channels)) return "a kind of AAC that is not supported";
        (track.Codec, track.SampleRate, track.Channels, track.Setup, state.PacketFrames, state.PacketRate) = (RecordingCodec.Aac, output, channels, setup.ToArray(), AacFrames, rate);
        return null;
    }

    private static string Name(uint tag)
    {
        Span<char> name = stackalloc char[4];
        for (var i = 0; i < 4; i++) name[i] = (char)(tag >> 24 - 8 * i & 0xFF) is >= ' ' and <= '~' and var letter ? letter : '?';
        return new(name);
    }

    /// <summary>Digs the AudioSpecificConfig out of the nested descriptors of ISO/IEC 14496-1.</summary>
    private static bool ReadSetup(ReadOnlySpan<byte> box, out ReadOnlySpan<byte> setup)
    {
        setup = default;
        var at = 4;
        while (at < box.Length)
        {
            int kind = box[at++], length = 0;
            for (var i = 0; i < 4 && at < box.Length; i++)
            {
                var part = box[at++];
                length = length << 7 | part & 127;
                if (part < 128) break;
            }
            switch (kind)
            {
                case 3 when at + 3 <= box.Length:
                    var flags = box[at + 2];
                    at += 3 + ((flags & 0x80) != 0 ? 2 : 0);
                    if ((flags & 0x40) != 0) at += at < box.Length ? 1 + box[at] : 1;
                    if ((flags & 0x20) != 0) at += 2;
                    break;
                case 4 when at + 13 <= box.Length:
                    if (box[at] is not (0x40 or 0x67)) return false; // 0x40 is AAC, 0x67 the MPEG-2 name of the same thing
                    at += 13;
                    break;
                case 5:
                    if (length < 2 || length > box.Length - at) return false;
                    setup = box.Slice(at, length);
                    return true;
                default:
                    at += length;
                    break;
            }
        }
        return false;
    }

    /// <summary>The first fields of the AudioSpecificConfig (ISO/IEC 14496-3, 1.6.2.1). A packet always holds 1024 frames at <paramref name="rate"/>.</summary>
    private static bool ReadAac(ReadOnlySpan<byte> setup, out int rate, out int output, out int channels)
    {
        var bits = new Bits(setup);
        var kind = bits.Kind();
        rate = output = bits.Rate();
        channels = bits.Take(4);
        var doubled = kind is 5 or 29;
        if (doubled)
        {
            output = bits.Rate();
            kind = bits.Kind();
        }
        var shortFrames = bits.Take(1) == 1;                  // 960 instead of 1024
        if (bits.Take(1) == 1) bits.Take(14);                 // delay of a coder below this one
        bits.Take(1);
        if (channels == 0) channels = bits.Program();
        // HE-AAC can also be noted behind all this, where old players do not look (1.6.5).
        if (!doubled && bits.Take(11) == 0x2B7 && bits.Take(5) == 5 && bits.Take(1) == 1 && bits.Rate() is var other && other >= rate) output = other;
        return kind == 2 && !shortFrames && channels is 1 or 2 && rate is >= 8_000 and <= 48_000 && output is >= 7_000 and <= 96_000;
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private static ReadOnlySpan<int> Rates => [96_000, 88_200, 64_000, 48_000, 44_100, 32_000, 24_000, 22_050, 16_000, 12_000, 11_025, 8_000, 7_350];
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at;

        public int Take(int count)
        {
            var value = 0;
            for (; count > 0; count--, _at++) value = value << 1 | (_at >> 3 < _data.Length ? _data[_at >> 3] >> 7 - (_at & 7) & 1 : 0);
            return value;
        }

        public int Kind() => Take(5) is var kind && kind == 31 ? 32 + Take(6) : kind;

        /// <summary>The channels listed one by one (4.4.1.1). Returns how many there are.</summary>
        public int Program()
        {
            Take(10); // number, kind of AAC and rate
            var pairs = Take(4) + Take(4) + Take(4); // in front, at the sides and behind; each is one channel or two
            var (low, data, coupled) = (Take(2), Take(3), Take(4));
            for (var i = 0; i < 2; i++) if (Take(1) == 1) Take(4);
            if (Take(1) == 1) Take(3);
            var count = low;
            for (; pairs > 0; pairs--) { count += 1 + Take(1); Take(4); }
            Take(4 * low + 4 * data + 5 * coupled);
            _at = _at + 7 & ~7;
            Take(8 * Take(8)); // a comment
            return count;
        }

        public int Rate() => Take(4) is var code && code == 15 ? Take(24) : code < Rates.Length ? Rates[code] : 0;
    }

    /// <summary>The index of an ordinary file: how big the packets are, how they are grouped and where the groups lie.</summary>
    private static void ReadTable(ReadOnlySpan<byte> table, ReadOnlySpan<byte> data, State state, Track track)
    {
        var sizes = Find(table, "stsz"u8.Tag);
        var bits = 32; // of one size
        if (sizes.IsEmpty && (sizes = Find(table, "stz2"u8.Tag)).Length >= 12 && (bits = sizes[7]) is not (4 or 8 or 16)) return;
        var groups = Find(table, "stsc"u8.Tag);
        var places = Find(table, "stco"u8.Tag);
        var wide = places.IsEmpty;
        if (wide) places = Find(table, "co64"u8.Tag);
        if (sizes.Length < 12 || groups.Length < 8 || places.Length < 8) return; // normal in a fragmented file
        long same = bits == 32 ? BinaryPrimitives.ReadUInt32BigEndian(sizes[4..]) : 0, left = BinaryPrimitives.ReadUInt32BigEndian(sizes[8..]);
        if (same == 0 && left > (sizes.Length - 12) * 8L / bits) (left, track.Complete) = ((sizes.Length - 12) * 8L / bits, false);
        var step = wide ? 8 : 4;
        long placeCount = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(places[4..]), (places.Length - 8) / step);
        long groupCount = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(groups[4..]), (groups.Length - 8) / 12);
        long group = 0, each = 0;
        var index = 0;
        var own = true; // whether the packets are of the kind that the first description describes
        var times = Find(table, "stts"u8.Tag);
        var (entry, more, length, timed) = (0, 0L, 0L, 0.0);
        for (var place = 0; place < placeCount && left > 0; place++)
        {
            while (group < groupCount && BinaryPrimitives.ReadUInt32BigEndian(groups[(8 + (int)group * 12)..]) <= place + 1)
            {
                each = BinaryPrimitives.ReadUInt32BigEndian(groups[(12 + (int)group * 12)..]);
                own = BinaryPrimitives.ReadUInt32BigEndian(groups[(16 + (int)group++ * 12)..]) <= 1;
            }
            var offset = wide ? BinaryPrimitives.ReadInt64BigEndian(places[(8 + place * 8)..]) : BinaryPrimitives.ReadUInt32BigEndian(places[(8 + place * 4)..]);
            for (var i = 0L; i < each && left > 0; i++, left--)
            {
                var size = same != 0 ? same : bits switch
                {
                    4 => sizes[12 + index / 2] >> (index % 2 == 0 ? 4 : 0) & 15,
                    8 => sizes[12 + index],
                    16 => BinaryPrimitives.ReadUInt16BigEndian(sizes[(12 + index * 2)..]),
                    _ => BinaryPrimitives.ReadUInt32BigEndian(sizes[(12 + index * 4)..]),
                };
                index++;
                // When this packet begins, by the table and by the packets before it.
                state.Drift = Math.Max(state.Drift, Math.Abs(state.Timed - track.Seconds - state.Missing));
                for (; more == 0 && 16 + entry * 8 <= times.Length; entry++)
                    (more, length) = (BinaryPrimitives.ReadUInt32BigEndian(times[(8 + entry * 8)..]), BinaryPrimitives.ReadUInt32BigEndian(times[(12 + entry * 8)..]));
                if (more == 0) state.Drift = double.PositiveInfinity;
                else (state.Timed, more) = ((timed += length) / Math.Max(1, state.Scale), more - 1);
                if (!AddPacket(data, offset, size, own, state, track)) return;
                offset += size;
            }
        }
        if (left > 0) track.Complete = false;
    }

    private static bool BeginsAtZero(ReadOnlySpan<byte> fragment)
    {
        var time = Find(Find(fragment, "traf"u8.Tag), "tfdt"u8.Tag);
        return time.Length >= 8 && !time[4..].ContainsAnyExcept((byte)0);
    }

    private static bool ReadFragment(ReadOnlySpan<byte> fragment, int start, ReadOnlySpan<byte> data, State state, Track track)
    {
        for (var at = 0; at < fragment.Length;)
        {
            if (!ReadBox(fragment[at..], out var name, out var header, out var size) || size > fragment.Length - at) { (track.Complete, state.Lost) = (false, true); break; }
            var box = fragment.Slice(at + header, (int)size - header);
            at += (int)size;
            if (name != "traf"u8.Tag) { state.Lost |= !IsKnown(name); continue; }
            var about = Find(box, "tfhd"u8.Tag);
            if (about.Length < 8 || BinaryPrimitives.ReadInt32BigEndian(about[4..]) != state.Id) { state.Lost |= about.Length < 8; continue; }
            var flags = BinaryPrimitives.ReadInt32BigEndian(about);
            var field = 8;
            long origin = start;
            long usual = state.DefaultSize;
            var own = state.DefaultOwn;
            if ((flags & 1) != 0 && about.Length >= field + 8) origin = BinaryPrimitives.ReadInt64BigEndian(about[field..]);
            field += (flags & 1) != 0 ? 8 : 0;
            if ((flags & 2) != 0 && about.Length >= field + 4) own = BinaryPrimitives.ReadUInt32BigEndian(about[field..]) <= 1;
            field += ((flags & 2) != 0 ? 4 : 0) + ((flags & 8) != 0 ? 4 : 0);
            if ((flags & 16) != 0 && about.Length >= field + 4) usual = BinaryPrimitives.ReadUInt32BigEndian(about[field..]);
            var before = track.Seconds + state.Missing;
            var time = Find(box, "tfdt"u8.Tag);
            if (time.Length < (time.Length > 0 && time[0] == 1 ? 12 : 8)) state.Drift = double.PositiveInfinity;
            else
            {
                var begin = (time[0] == 1 ? BinaryPrimitives.ReadUInt64BigEndian(time[4..]) : BinaryPrimitives.ReadUInt32BigEndian(time[4..])) / (double)Math.Max(1, state.Scale);
                state.Drift = Math.Max(state.Drift, Math.Abs(begin - before));
                state.Timed = Math.Max(state.Timed, begin);
                // A number and time left out together are a lost fragment. Time alone is left out when somebody pauses, a number when a track is removed.
                if (state.Skipped && begin - before > state.Behind + state.Usual / 2.0 / state.PacketRate) track.Complete = false;
                (state.Skipped, state.Behind) = (false, begin - before);
            }
            if (!ReadRuns(box, origin, usual, own, data, state, track)) return false;
            state.Timed += track.Seconds + state.Missing - before;
        }
        return true;
    }

    private static bool ReadRuns(ReadOnlySpan<byte> boxes, long origin, long usual, bool own, ReadOnlySpan<byte> data, State state, Track track)
    {
        var offset = origin;
        for (var at = 0; at < boxes.Length;)
        {
            if (!ReadBox(boxes[at..], out var name, out var header, out var size) || size > boxes.Length - at) { (track.Complete, state.Lost) = (false, true); break; }
            var box = boxes.Slice(at + header, (int)size - header);
            at += (int)size;
            if (name != "trun"u8.Tag || box.Length < 8) { state.Lost |= !IsKnown(name); continue; }
            var flags = BinaryPrimitives.ReadInt32BigEndian(box);
            long count = BinaryPrimitives.ReadUInt32BigEndian(box[4..]);
            var field = 8;
            if ((flags & 1) != 0 && box.Length >= field + 4) offset = origin + BinaryPrimitives.ReadInt32BigEndian(box[field..]);
            field += ((flags & 1) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 4 : 0);
            var before = (flags & 0x100) != 0 ? 4 : 0;
            var step = before + ((flags & 0x200) != 0 ? 4 : 0) + ((flags & 0x400) != 0 ? 4 : 0) + ((flags & 0x800) != 0 ? 4 : 0);
            for (var i = 0L; i < count; i++, field += step)
            {
                if (step > 0 && field + step > box.Length) { (track.Complete, state.Lost) = (false, true); break; }
                var length = (flags & 0x200) != 0 ? BinaryPrimitives.ReadUInt32BigEndian(box[(field + before)..]) : usual;
                if (!AddPacket(data, offset, length, own, state, track)) return track.Verdict == Verdict.Fine;
                offset += length;
            }
            state.Lost |= step > 0 && field < box.Length;
        }
        return true;
    }

    /// <summary>What may stand in a fragment besides the packets. Any other name can be a damaged one that hides some of them.</summary>
    private static bool IsKnown(uint name)
    {
        var known = "mfhdpsshtfhdtfdtsdtpsbgpsgpdsubssaizsaiosencuuidfreeskipmetaudta"u8;
        for (; known.Length > 0; known = known[4..]) if (known.Tag == name) return true;
        return false;
    }

    /// <summary>False when there is no point in going on: the packet lies outside the file or the recording is over the limit.</summary>
    private static bool AddPacket(ReadOnlySpan<byte> data, long offset, long size, bool own, State state, Track track)
    {
        // Every packet has at least one byte of its own, so an index with more packets than that names the same ones over and over.
        if (++state.Count > data.Length) { track.Damaged("the index names more packets than the file can hold"); return false; }
        if (size == 0 || !own)
        {
            state.Missing += state.Usual / (double)state.PacketRate;
            track.Complete = false;
            return true;
        }
        if (offset < 0 || offset > data.Length - size) { track.Complete = false; return false; }
        var frames = state.PacketFrames > 0 ? state.PacketFrames : OpusPacket.Frames(data.Slice((int)offset, (int)size));
        if (frames == 0)
        {
            state.Missing += state.Usual / (double)state.PacketRate;
            track.Complete = false;
            return ++state.Broken < MostBroken;
        }
        state.Usual = frames;
        return track.Add(frames / (double)state.PacketRate, new((int)offset, (int)size, frames));
    }

    extension(ReadOnlySpan<byte> name)
    {
        /// <summary>A box name as a number, to compare without slicing.</summary>
        private uint Tag => BinaryPrimitives.ReadUInt32BigEndian(name);
    }
}
