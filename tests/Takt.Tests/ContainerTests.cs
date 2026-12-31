using System.Buffers.Binary;
using System.Diagnostics;
using Takt.Containers;
using Xunit;

namespace Takt.Tests;

/// <summary>Files put together by hand: legal ones that encoders rarely write, and hostile ones that random damage would never hit.</summary>
public sealed class ContainerTests
{
    private static readonly byte[] Silence = [0x18, 0xFF, 0xFE]; // 60 ms of Opus

    // WebM

    [Fact]
    public void Sound_cannot_hide_behind_padding()
    {
        // Every packet is followed by a request to drop a whole second.
        byte[] group = [0xA0, 0x80 | 16, 0xA1, 0x87, 0x81, 0, 0, 0, .. Silence, 0x75, 0xA2, 0x84, 0x3B, 0x9A, 0xCA, 0x00];
        Refused(Samples.WebM([], [.. Enumerable.Repeat(group, 100_000).SelectMany(b => b)]), RecordingRejection.TooLong);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Padding_belongs_to_the_block_beside_it(bool first)
    {
        byte[] block = [0xA1, 0x87, 0x81, 0, 0, 0, .. Silence], padding = [0x75, 0xA2, 0x84, 0x01, 0x31, 0x2D, 0x00]; // 20 ms
        byte[] ours = first ? [.. padding, .. block] : [.. block, .. padding];
        byte[] foreign = [0xA1, 0x87, 0x82, 0, 0, 0, .. Silence, .. padding]; // of another track
        var file = Samples.WebM([], [0xA0, 0x90, .. foreign, 0xA0, 0x90, .. ours, 0xA0, 0x90, .. foreign]);
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.Equal((0.040, true), (Math.Round(info.Duration.TotalSeconds, 6), info.Complete));
    }

    [Theory, InlineData(127), InlineData(128), InlineData(126)]
    public void Packets_laced_together_are_all_found(int size)
    {
        byte[] packet = [0x18, .. new byte[size - 1]];
        byte[] lace = size < 127 ? [(byte)(0x80 | size)] : size == 127 ? [0xFF] : [0x40, (byte)size];
        byte[] body = [0x81, 0, 0, 0x86, 2, .. lace, 0xBF, .. packet, .. packet, .. packet]; // three of the same size
        Assert.True(RecordingInfo.TryRead(Samples.WebM([], [0xA3, (byte)(0x40 | body.Length >> 8), (byte)body.Length, .. body]), out var info));
        Assert.Equal((0.18, true), (Math.Round(info.Duration.TotalSeconds, 6), info.Complete));
    }

    [Fact]
    public void Blocks_that_promise_packets_they_lack_cost_nothing()
    {
        byte[] block = [0xA3, 0x85, 0x81, 0, 0, 0x84, 0xFF];
        Refused(Samples.WebM([], [.. Enumerable.Repeat(block, 1_000_000).SelectMany(b => b)]), RecordingRejection.Damaged);
    }

    // MP4

    [Fact]
    public void An_index_cannot_name_broken_packets_forever()
    {
        var chrome = Samples.File("chrome.mp4");
        var end = chrome.AsSpan().IndexOf("moof"u8) - 4;
        var run = Box("trun"u8, [0, 0, 0, 1, 0, 0x0D, 0xBB, 0xA0, 0, 0, 0, 0]); // 900,000 packets of the usual size, one byte
        var id = chrome.AsSpan(chrome.AsSpan().IndexOf("tkhd"u8) + 24, 4);
        var about = Box("tfhd"u8, [0, 0, 0, 0x10, .. id, 0, 0, 0, 1]);
        var broken = new byte[1_000_000];
        Array.Fill(broken, (byte)0x03);
        var fragment = Box("moof"u8, Box("traf"u8, [.. about, .. Enumerable.Repeat(run, 50_000).SelectMany(b => b)]));
        // The packets start right after the fragment.
        for (var at = 16 + about.Length; at < fragment.Length; at += run.Length) BinaryPrimitives.WriteInt32BigEndian(fragment.AsSpan(at + 16), fragment.Length + 8);
        Refused([.. chrome[..end], .. fragment, .. Box("mdat"u8, broken)], RecordingRejection.Damaged);
    }

    [Fact]
    public void A_million_tracks_cost_nothing()
    {
        var track = Box("trak"u8, Box("mdia"u8, Box("hdlr"u8, [0, 0, 0, 0, 0, 0, 0, 0, .. "soun"u8])));
        var movie = Box("moov"u8, [.. Enumerable.Repeat(track, 1_000_000).SelectMany(b => b), .. Box("mvhd"u8, new byte[100])]);
        Refused([.. Box("ftyp"u8, "isom"u8), .. movie], RecordingRejection.UnsupportedCodec);
    }

    [Fact]
    public void A_part_chosen_by_the_edit_list_is_the_part_we_get()
    {
        var file = Samples.File("tone-opus.mp4");
        var whole = Samples.Sound(RecordingTests.Done(file));
        var edit = file.AsSpan().IndexOf("elst"u8) + 12;
        var scale = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(file.AsSpan().IndexOf("mvhd"u8) + 16));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(edit), scale / 2);        // half a second
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(edit + 4), 312 + 96_000); // from the second second on
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.Equal(0.5, info.Duration.TotalSeconds, 0.0001);
        var part = Samples.Sound(RecordingTests.Done(file));
        Assert.Equal(8_000, part.Length);
        for (var i = 200; i < 7_800; i++) Assert.InRange(part[i] - whole[32_000 + i], -200, 200);
    }

    // Ogg

    [Fact]
    public void Pages_that_hide_their_position_are_counted()
    {
        var file = Positions(Samples.File("firefox.ogg"), (position, _) => position > 0 ? -1 : position);
        Assert.Equal(RecordingRejection.TooLong, RecordingTests.Rejected(file, new() { MaxDuration = TimeSpan.FromSeconds(3) }));
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.False(info.Complete);
        Assert.InRange(info.Duration.TotalSeconds, 4.9, 5.1);
    }

    [Theory, InlineData("firefox.ogg", 5.004, 0.03, 1_000_000_000), InlineData("tone-vorbis.ogg", 3, 1.6, 1_000_000_000), InlineData("tone-vorbis.ogg", 3, 1.6, 480_000),
     InlineData("tone-flac.ogg", 3.002, 0, 1), InlineData("tone-flac.ogg", 3.002, 0, 160_000), InlineData("tone-flac.ogg", 3.002, 0, 1_000_000_000)]
    public void A_piece_of_a_long_stream_is_as_long_as_the_piece(string name, double seconds, double less, int later)
    {
        var file = Positions(Samples.File(name), (position, _) => position > 0 ? position + later : position);
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.InRange(info.Duration.TotalSeconds, seconds - less - 0.0001, seconds + (less > 0 ? 0.03 : 0.0001));
        var (piece, whole) = (RecordingTests.Done(file), RecordingTests.Done(Samples.File(name)));
        Assert.True(piece.Complete);
        Assert.Equal(whole.Bytes, piece.Bytes);
    }

    [Theory, InlineData(0, 0), InlineData(0, 160_000), InlineData(1, 160_000)]
    public void Flac_in_ogg_need_not_say_how_many_headers_it_has(int headers, int later)
    {
        var file = Samples.File("tone-flac.ogg");
        var count = file.AsSpan().IndexOf("\u007FFLAC"u8) + 7;
        Assert.Equal((0, 1), (file[count], file[count + 1]));
        file[count + 1] = (byte)headers; // zero means that nobody knows
        file = Positions(file, (position, _) => position > 0 ? position + later : position);
        var done = RecordingTests.Done(file);
        Assert.Equal(3.002, done.Source.Duration.TotalSeconds, 0.0001);
        Assert.True(done.Complete);
        Assert.Equal(RecordingTests.Done(Samples.File("tone-flac.ogg")).Bytes, done.Bytes);
    }

    [Fact]
    public void A_page_with_a_broken_size_does_not_take_the_next_ones_with_it()
    {
        var file = Samples.File("firefox.ogg");
        var page = 0;
        for (var i = 0; i < 4; i++) page += 4 + file.AsSpan(page + 4).IndexOf("OggS"u8);
        file.AsSpan(page + 27, file[page + 26]).Fill(255);
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.False(info.Complete);
        Assert.InRange(info.Duration.TotalSeconds, 4.7, 4.8); // a page holds 0.26 s
    }

    // FLAC, MP3, WAV

    [Fact]
    public void A_flac_cut_in_its_last_block_is_not_complete()
    {
        var file = Samples.File("tone.flac");
        Assert.True(RecordingTests.Done(file).Complete);
        foreach (var cut in (int[])[1, 2, 3, 10, 50, 200, 500]) Assert.False(RecordingTests.Done(file[..^cut]).Complete, $"{cut} bytes");
    }

    [Fact]
    public void A_very_short_mp3_with_a_tag_is_an_mp3()
    {
        var file = Samples.File("tone.mp3");
        var frame = file.AsSpan(1000).IndexOf((ReadOnlySpan<byte>)[0xFF, 0xFB]) + 1000;
        var length = file.AsSpan(frame + 4).IndexOf((ReadOnlySpan<byte>)[0xFF, 0xFB]) + 4;
        byte[] tag = [.. "TAG"u8, .. new byte[124], 0xFF];
        Assert.True(RecordingInfo.TryRead([.. file[frame..(frame + length)], .. tag], out var info));
        Assert.Equal((RecordingFormat.Mp3, 0.024, true), (info.Format, Math.Round(info.Duration.TotalSeconds, 6), info.Complete));
        Assert.True(RecordingInfo.TryRead([.. file, 0, 0, 0, .. tag[..60], 0xFF, .. tag[61..]], out info) && info.Complete);
    }

    [Fact]
    public void A_wav_without_a_size_goes_on_to_the_end_but_an_empty_one_is_empty()
    {
        byte[] head = [.. "WAVEfmt "u8, 16, 0, 0, 0, 1, 0, 1, 0, 0x80, 0x3E, 0, 0, 0, 0x7D, 0, 0, 2, 0, 16, 0, .. "data"u8, 0, 0, 0, 0];
        byte[] killed = [.. "RIFF"u8, 0, 0, 0, 0, .. head, .. new byte[32_000]];
        Assert.Equal(1, RecordingTests.Done(killed).Duration.TotalSeconds, 0.001);
        byte[] empty = [.. "RIFF"u8, 0, 0, 0, 0, .. head, .. "LIST"u8, 0x90, 1, 0, 0, .. new byte[400]];
        BinaryPrimitives.WriteInt32LittleEndian(empty.AsSpan(4), empty.Length - 8);
        Assert.Equal(RecordingRejection.Damaged, RecordingTests.Rejected(empty));
    }

    private static byte[] Box(ReadOnlySpan<byte> name, ReadOnlySpan<byte> body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        name.CopyTo(box.AsSpan(4));
        body.CopyTo(box.AsSpan(8));
        return box;
    }

    /// <summary>Changes the position of every page and corrects its checksum.</summary>
    private static byte[] Positions(byte[] file, Func<long, int, long> change)
    {
        for (int at = 0, page = 0; at < file.Length; page++)
        {
            var size = 27 + file[at + 26];
            for (var i = 0; i < file[at + 26]; i++) size += file[at + 27 + i];
            BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(at + 6), change(BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(at + 6)), page));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at + 22), Ogg.Checksum(file.AsSpan(at, size)));
            at += size;
        }
        return file;
    }

    private static void Refused(byte[] file, RecordingRejection expected)
    {
        Recording.Process(file[..100]);
        Assert.Equal(expected, LimitTests.Quickly(1000, () => RecordingTests.Rejected(file)));
    }
}
