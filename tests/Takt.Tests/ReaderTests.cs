using System.Buffers.Binary;
using System.Diagnostics;
using Xunit;

namespace Takt.Tests;

/// <summary>
/// Files that are unusual, damaged or built to do harm. Each of these tests once failed: the file was read differently when measured and
/// when decoded, a small damage took the rest of the recording with it, or a few bytes cost minutes of work.
/// </summary>
public sealed class ReaderTests
{
    // 1. Time that grows with the square of the size

    [Fact]
    public void Measuring_fragments_that_share_their_packets_ends_soon()
    {
        var file = SharedFragments(300_000, 5_000);
        Soon(() => RecordingInfo.TryRead(file, out _), $"{file.Length} bytes");
    }

    [Fact]
    public void Measuring_an_index_whose_groups_share_their_packets_ends_soon()
    {
        var file = SharedGroups(150_000, 10_000);
        Soon(() => RecordingInfo.TryRead(file, out _), $"{file.Length} bytes");
    }

    // 2. FLAC

    [Theory, InlineData(48_000, 1), InlineData(384_000, 8)]
    public void A_flac_that_skips_numbers_plays_as_long_as_measured(int rate, int channels)
    {
        // Every block names a number a little less than a minute after the one before, and the decoder fills the gaps with silence.
        var step = 59 * rate / 65_535;
        var file = Flac(rate, channels, Enumerable.Range(0, 61).Select(i => i * Math.Min(step, 1000)));
        Assert.True(RecordingInfo.TryRead(file, out var info));
        var clock = Stopwatch.GetTimestamp();
        var result = Recording.Process(file);
        Note($"{file.Length} bytes, measured {info.Duration.TotalSeconds:F1} s, {Tell(result)}, {Stopwatch.GetElapsedTime(clock).TotalSeconds:F1} s of work");
        var done = Assert.IsType<RecordingResult.Done>(result);
        Assert.Equal(info.Duration.TotalSeconds, done.Duration.TotalSeconds, 0.1);
    }

    [Fact]
    public void Gaps_in_a_flac_are_not_sound()
    {
        var file = Flac(384_000, 8, Enumerable.Range(0, 12).Select(i => i * 345));
        var (clock, before) = (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
        Same(file, 12 * 65_535 / 384_000.0, complete: false);
        Note($"{file.Length} bytes, {Stopwatch.GetElapsedTime(clock).TotalSeconds:F1} s, {(GC.GetAllocatedBytesForCurrentThread() - before) >> 20} MB");
        Assert.InRange(Stopwatch.GetElapsedTime(clock).TotalSeconds, 0, 2);
    }

    [Fact]
    public void A_broken_block_of_a_flac_does_not_take_the_rest_with_it()
    {
        var file = Samples.File("tone.flac");
        file[file.Length * 4 / 10] ^= 0x55;
        Same(file, 3.0, 0.3);
    }

    [Fact]
    public void A_flac_without_a_total_keeps_its_last_block_before_an_id3v1_tag()
    {
        byte[] file = [.. Samples.File("tone.flac"), .. "TAG"u8, .. new byte[125]];
        file[21] &= 0xF0; // the total number of samples: 36 bits
        file.AsSpan(22, 4).Clear();
        Same(file, 3.002, 0.005, complete: true);
    }

    [Fact]
    public void A_flac_behind_an_id3_tag_is_a_flac()
    {
        byte[] file = [.. Id3(2_000), .. Samples.File("tone.flac")];
        Assert.True(RecordingInfo.TryRead(file, out var info), Tell(Recording.Process(file)));
        Assert.Equal(RecordingFormat.Flac, info.Format);
        Same(file);
    }

    // 3. MP3

    [Fact]
    public void An_mp3_whose_writer_was_killed_keeps_its_sound()
    {
        // FFmpeg puts zeros in the Xing frame and fills them in at the end.
        var file = Samples.File("tone.mp3");
        file.AsSpan(Xing(file) + 8, 8).Clear();
        Same(file);
    }

    [Fact]
    public void Two_mp3_files_put_together_play_one_after_another()
    {
        var file = Samples.File("tone.mp3");
        Same([.. file, .. file], 6.0, 0.1, complete: true);
    }

    [Fact]
    public void An_mp3_goes_on_behind_an_old_tag()
    {
        var frames = Bare(Samples.File("tone.mp3"));
        Same([.. frames, .. "TAG"u8, .. new byte[125], .. frames]);
    }

    [Theory, InlineData(1_000), InlineData(-500)]
    public void An_mp3_that_starts_in_the_middle_of_a_frame_or_with_zeros_is_an_mp3(int cut)
    {
        var frames = Bare(Samples.File("tone.mp3"));
        Same(cut > 0 ? frames[cut..] : [.. new byte[-cut], .. frames], 3.0, 0.2);
    }

    [Fact]
    public void An_mp3_with_a_tag_at_its_end_is_complete()
    {
        Same([.. Bare(Samples.File("tone.mp3")), .. Id3(100)], 3.048, 0.03, complete: true);
    }

    [Fact]
    public void A_hole_in_an_mp3_is_as_long_as_measured()
    {
        // 8 kHz at 8 kb/s: 72 bytes hold 72 ms.
        byte[] frame = [0xFF, 0xE3, 0x18, 0xC0, .. new byte[68]];
        var rubbish = new byte[1_000_000];
        Array.Fill(rubbish, (byte)1);
        var frames = Enumerable.Repeat(frame, 14).SelectMany(b => b).ToArray();
        Same([.. frames, .. rubbish, .. frames]);
    }

    // 4. Ogg

    [Fact]
    public void Lost_pages_are_as_long_as_measured()
    {
        // Every page says that nearly a minute is missing before it.
        var file = new List<byte>(Start(1));
        for (var i = 1; i <= 60; i++) file.AddRange(Page(1, i == 60 ? 4 : 0, i * 59 * 48_000L, 2 * i, Silence));
        Same([.. file]);
    }

    [Fact]
    public void One_lost_page_is_as_long_as_measured()
    {
        var file = Samples.File("firefox.ogg");
        var (from, to) = (PageAt(file, 6), PageAt(file, 9));
        Same([.. file[..from], .. file[to..]]);
    }

    [Fact]
    public void Only_the_last_page_can_be_cut_by_its_position()
    {
        // The position is right on the first page and stands still afterwards.
        var ten = Enumerable.Repeat(Silence, 10).ToArray();
        var file = new List<byte>(Start(1));
        for (var i = 0; i < 100; i++) file.AddRange(Page(1, i == 99 ? 4 : 0, 28_800, 2 + i, ten));
        Same([.. file]);
    }

    [Fact]
    public void Positions_counted_at_another_rate_give_the_length_of_the_packets()
    {
        var ten = Enumerable.Repeat(Silence, 10).ToArray();
        var file = new List<byte>(Start(1));
        for (var i = 1; i <= 20; i++) file.AddRange(Page(1, i == 20 ? 4 : 0, i * 28_800 / 3, 1 + i, ten));
        Same([.. file], 12);
    }

    [Fact]
    public void A_page_near_the_end_with_a_broken_size_does_not_take_the_next_ones_with_it()
    {
        // Twenty seconds of speech at 16 kb/s, a second in a page. The tenth page says that it is 12 KB long, more than the file still has.
        var packet = new byte[40];
        packet[0] = 0x08; // 20 ms
        var file = new List<byte>(Start(1));
        var broken = 0;
        for (var i = 1; i <= 20; i++)
        {
            if (i == 15) broken = file.Count;
            file.AddRange(Page(1, i == 20 ? 4 : 0, i * 48_000, 1 + i, [.. Enumerable.Repeat(packet, 50)]));
        }
        var bytes = file.ToArray();
        bytes.AsSpan(broken + 27, 50).Fill(255);
        Same(bytes, 19, 1.1);
        Assert.True(RecordingInfo.TryRead(bytes, out var info));
        Assert.Equal(19, info.Duration.TotalSeconds, 0.01);
    }

    [Fact]
    public void An_empty_stream_does_not_hide_the_next_one()
    {
        byte[] file = [.. Start(1), .. Page(1, 4, 0, 2), .. Samples.File("firefox.ogg")];
        Same(file, 5.004, 0.01);
    }

    [Fact]
    public void A_broken_packet_in_ogg_is_noticed()
    {
        var file = new List<byte>(Start(1));
        for (var i = 0; i < 20; i++) file.AddRange(Page(1, i == 19 ? 4 : 0, (i + 1) * 2_880, 2 + i, i == 5 ? [0x1B, 0x00] : Silence));
        Assert.True(RecordingInfo.TryRead(file.ToArray(), out var info));
        Note($"{info.Duration.TotalSeconds:F3} s, {Tell(Recording.Process(file.ToArray()))}");
        Assert.False(info.Complete);
    }

    [Fact]
    public void Streams_with_other_channels_one_after_another()
    {
        byte[] file = [.. Start(1), .. Page(1, 4, 2_880 * 10, 2, [.. Enumerable.Repeat(Silence, 10)]), .. Start(2, 2), .. Page(2, 4, 2_880 * 10, 2, [.. Enumerable.Repeat(Silence, 10)])];
        Same(file);
    }

    private static void Soon(Action work, string about)
    {
        RecordingInfo.TryRead(Samples.File("tone.m4a"), out _);
        var clock = Stopwatch.GetTimestamp();
        work();
        var time = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
        Note($"{about}: {time:F0} ms");
        Assert.InRange(time, 0, 1000);
    }

    [Fact]
    public void Sixteen_streams_in_one_packet_are_refused()
    {
        // Channel mapping 255 with sixteen stereo streams, each of two bytes of silence. They cost as much as sixteen recordings.
        byte[] head = [.. "OpusHead"u8, 1, 16, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 255, 16, 16, .. Enumerable.Range(0, 16).Select(i => (byte)i)];
        byte[] packet = [.. Enumerable.Repeat<byte[]>([0xFC, 2, 0xFF, 0xFE], 15).SelectMany(b => b), 0xFC, 0xFF, 0xFE];
        var file = new List<byte>([.. Page(1, 2, 0, 0, head), .. Page(1, 0, 0, 1, [.. "OpusTags"u8, 0, 0, 0, 0, 0, 0, 0, 0])]);
        for (var i = 1; i <= 60; i++) file.AddRange(Page(1, i == 60 ? 4 : 0, i * 48_000, 1 + i, [.. Enumerable.Repeat(packet, 50)]));
        Refused([.. file]);
    }

    // 5. MP4

    [Fact]
    public void The_limit_counts_what_has_to_be_decoded()
    {
        // One second is left after trimming, as QuickTime does it: the rest stays in the file.
        var edits = Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, 0, 0, 0, 1, .. Big(48_000), .. Big(24_000), 0, 1, 0, 0]));
        var file = Mp4(Packets("tone.m4a"), Description("tone.m4a"), edits: edits);
        Same(file, 1);
        Assert.Equal(RecordingRejection.TooLong, RecordingTests.Rejected(file, new() { MaxDuration = TimeSpan.FromSeconds(1.5) }));
    }

    [Fact]
    public void Aac_that_cannot_be_decoded_is_not_measured()
    {
        // 96 kHz, as some recorders on Android write it: the core decoder ends at 48 kHz.
        var file = Samples.File("tone.m4a");
        var setup = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x05, 0x80, 0x80, 0x80]) + 5;
        Note(Convert.ToHexString(file, setup, 5));
        file[setup] = 0x10;                                             // AAC-LC, 96 kHz, one channel
        file[setup + 1] = 0x08;
        Refused(file);
    }

    [Fact]
    public void An_empty_packet_does_not_take_the_rest_with_it()
    {
        var packets = Packets("tone.m4a");
        packets.Insert(20, []);
        Same(Mp4(packets, Description("tone.m4a")), 143 * 1024 / 48_000.0);
    }

    [Fact]
    public void A_broken_packet_does_not_take_the_rest_with_it()
    {
        var packets = Packets("tone.m4a");
        packets[20] = [.. packets[20].Select(b => (byte)~b)];
        Same(Mp4(packets, Description("tone.m4a")), 142 * 1024 / 48_000.0);
    }

    [Fact]
    public void Packets_with_another_description_are_left_out()
    {
        var (first, second) = (Packets("tone.m4a"), Packets("tone-apple-he.m4a"));
        byte[] entries = [.. Description("tone.m4a")[16..], .. Description("tone-apple-he.m4a")[16..]];
        var file = Mp4([.. first, .. second], Box("stsd"u8, [0, 0, 0, 0, 0, 0, 0, 2, .. entries]), first.Count);
        Same(file, first.Count * 1024 / 48_000.0, complete: false);
    }

    [Fact]
    public void Two_parts_chosen_by_an_edit_list_are_what_plays()
    {
        // From 0 to 0.5 s and from 2 to 2.5 s.
        var edits = Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, 0, 0, 0, 2, .. Big(24_000), .. Big(0), 0, 1, 0, 0, .. Big(24_000), .. Big(96_000), 0, 1, 0, 0]));
        Same(Mp4(Packets("tone.m4a"), Description("tone.m4a"), edits: edits), 1.0);
    }

    [Fact]
    public void An_audio_entry_of_the_newer_kind_is_understood()
    {
        // ISO/IEC 14496-12, 12.2.3: AudioSampleEntryV1 has the same fields as the old one, only its number differs. The 16 bytes more are QuickTime's.
        var table = Description("tone.m4a");
        table[8] = 1;           // version of stsd
        table[16 + 8 + 9] = 1;  // version of the entry
        Same(Mp4(Packets("tone.m4a"), table), 142 * 1024 / 48_000.0);
    }

    [Fact]
    public void The_second_track_of_a_fragment_without_a_place_is_refused()
    {
        // ISO/IEC 14496-12, 8.8.7: without a base in tfhd only the first track counts its places from the start of the fragment, the next
        // from the end of the one before. We have seen no program that writes this, so it is enough that nothing false comes out.
        var packets = Packets("tone.m4a");
        var file = Movie(Box("stbl"u8, [.. Description("tone.m4a"), .. Box("stts"u8, new byte[8]), .. Box("stsz"u8, new byte[12]), .. Box("stsc"u8, new byte[8]), .. Box("stco"u8, new byte[8])]), extends: true);
        var picture = new byte[5_000];
        byte[] Fragment(int place) => Box("moof"u8, [.. Box("mfhd"u8, new byte[8]),
            .. Box("traf"u8, [.. Box("tfhd"u8, [0, 0, 0, 0, .. Big(2)]), .. Box("trun"u8, [0, 0, 2, 1, .. Big(1), .. Big(place), .. Big(picture.Length)])]),
            .. Box("traf"u8, [.. Box("tfhd"u8, [0, 0, 0, 0, .. Big(1)]), .. Box("trun"u8, [0, 0, 2, 1, .. Big(packets.Count), .. Big(0), .. packets.SelectMany(p => Big(p.Length))])])]);
        file = [.. file, .. Fragment(Fragment(0).Length + 8), .. Box("mdat"u8, [.. picture, .. packets.SelectMany(p => p)])];
        Assert.Equal(RecordingRejection.Damaged, RecordingTests.Rejected(file));
    }

    [Theory, InlineData("wide"), InlineData("free"), InlineData("mdat")]
    public void An_old_quicktime_file_without_ftyp_is_recognised(string first)
    {
        var file = Samples.File("tone.m4a");
        byte[] start = [0, 0, 0, 28, .. System.Text.Encoding.ASCII.GetBytes(first)];
        start.CopyTo(file, 0);
        Same(file, 3.002, 0.01);
    }

    // 6. WAV

    [Theory, InlineData(12, 2), InlineData(20, 3)]
    public void Wav_that_cannot_be_decoded_is_not_measured(short bits, short bytes) => Refused(Wav(bits, bytes, 48_000 * bytes));

    [Fact]
    public void A_wav_from_a_pipe_is_complete()
    {
        // Programs that cannot go back write a size of nearly two gigabytes.
        var file = Wav(16, 2, 96_000);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), 0x7FFFF024);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40), 0x7FFFF000);
        Same(file, 1, complete: true);
    }

    private static byte[] Wav(short bits, short bytes, int size)
    {
        byte[] file = [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVEfmt "u8, 16, 0, 0, 0, 1, 0, 1, 0, 0x80, 0xBB, 0, 0, 0, 0, 0, 0, (byte)bytes, 0, (byte)bits, 0, .. "data"u8, 0, 0, 0, 0, .. new byte[size]];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28), 48_000 * bytes);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40), size);
        return file;
    }

    // 7. WebM

    [Fact]
    public void A_broken_element_in_a_webm_does_not_take_the_rest_with_it()
    {
        var file = Samples.File("chrome.webm");
        var block = file.AsSpan(20_000).IndexOf((ReadOnlySpan<byte>)[0xA3, 0x43]) + 20_000;
        Note($"at {block} of {file.Length}");
        file[block] = 0x01;
        Same(file, 6, 1);
    }

    private static void Refused(byte[] file)
    {
        Assert.False(RecordingInfo.TryRead(file, out _));
        Assert.Equal(RecordingRejection.UnsupportedCodec, RecordingTests.Rejected(file));
    }

    [Fact]
    public void A_webm_with_a_broken_cluster_is_read_to_its_end()
    {
        // The size of the second cluster begins with a zero byte, which no size does. The search for the next cluster must not find it again.
        byte[] cluster = [0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], block = [0xA3, 0x87, 0x81, 0, 0, 0x80, .. Silence];
        byte[] ten = [.. Enumerable.Repeat(block, 10).SelectMany(b => b)];
        Same(Samples.WebM(ten, [.. cluster[..4], 0, .. ten, .. cluster, .. ten]), 1.2, complete: false);
        Assert.True(RecordingInfo.TryRead(Samples.WebM(ten, [.. cluster[..4], 0]), out _));
        var many = Samples.WebM(ten, [.. Enumerable.Repeat(cluster[..4], 500_000).SelectMany(b => b)]);
        Soon(() => RecordingInfo.TryRead(many, out _), $"{many.Length} bytes of clusters");
    }

    [Fact]
    public void Only_the_first_sound_counts()
    {
        // The first track is AAC with six channels and the second a comment in stereo. A player would play the first, so we may not take the second.
        var table = Description("tone.m4a");
        var six = (byte[])table.Clone();
        var setup = six.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x05, 0x80, 0x80, 0x80]) + 5;
        six[setup + 1] = (byte)(six[setup + 1] & 0x87 | 6 << 3);
        Refused(TwoTracks(six, table));
        Refused(TwoTracks(six, table, group: 1));                                     // to choose from, for example by language
        Same(TwoTracks(six, table, group: 1, falls: true), 142 * 1024 / 48_000.0);    // the file itself says that it is the same sound
        Same(TwoTracks(six, table, off: true), 142 * 1024 / 48_000.0);                // the first is switched off, so players play the second
        Same(TwoTracks(six, table, preview: true), 142 * 1024 / 48_000.0);            // the first is only for the preview
        Refused(TwoTracks(table, six, off: true));

        byte[] Entry(string codec) => [0xD7, 0x81, 1, 0x83, 0x81, 2, 0x86, (byte)(0x80 | codec.Length), .. System.Text.Encoding.ASCII.GetBytes(codec)];
        var webm = Samples.WebM(Silence, 10);
        var tracks = webm.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x16, 0x54, 0xAE, 0x6B]);
        var other = Entry("A_VORBIS");
        webm[tracks + 4] += (byte)(other.Length + 2);
        Refused([.. webm[..(tracks + 5)], 0xAE, (byte)(0x80 | other.Length), .. other, .. webm[(tracks + 5)..]]);
    }

    [Fact]
    public void A_recording_as_long_as_the_limit_is_not_too_long()
    {
        // 12,500 frames of 24 ms are exactly five minutes, but their sum in binary fractions is a little more.
        byte[] frame = [0xFF, 0xFB, 0x14, 0xC0, .. new byte[92]];
        var file = Enumerable.Repeat(frame, 12_500).SelectMany(b => b).ToArray();
        Assert.Equal(300, Assert.IsType<RecordingResult.Done>(Recording.Process(file, limits: new() { MaxDuration = TimeSpan.FromMinutes(5) })).Duration.TotalSeconds, 0.001);
        Assert.Equal(RecordingRejection.TooLong, RecordingTests.Rejected(file, new() { MaxDuration = TimeSpan.FromMinutes(4.999) }));
    }

    [Fact]
    public void What_an_editor_cut_out_does_not_come_back()
    {
        // The part between the two edits is another sound here: silence instead of the tone.
        var packets = Packets("tone.m4a");
        var file = Mp4(packets, Description("tone.m4a"), edits: Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, 0, 0, 0, 2, .. Big(24_000), .. Big(24_000), 0, 1, 0, 0, .. Big(24_000), .. Big(96_000), 0, 1, 0, 0])));
        var request = new RecordingRequest { SampleRate = 48_000 };
        var whole = Samples.Sound(RecordingTests.Done(Mp4(packets, Description("tone.m4a")), request));
        Assert.Equal([.. whole[24_000..48_000], .. whole[96_000..120_000]], Samples.Sound(RecordingTests.Done(file, request)));
        // Out of order: refused, because we would have to repeat the sound.
        Refused(Mp4(packets, Description("tone.m4a"), edits: Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, 0, 0, 0, 2, .. Big(24_000), .. Big(96_000), 0, 1, 0, 0, .. Big(24_000), .. Big(0), 0, 1, 0, 0]))));
    }

    /// <summary>Times in an edit list count packets. When some of them are missing, or last longer than they play, they point at the wrong place.</summary>
    [Fact]
    public void What_was_cut_out_does_not_come_back_through_a_damaged_index()
    {
        var packets = Packets("tone.m4a");
        var table = Description("tone.m4a");
        byte[] Edits(params int[] numbers) => Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, .. Big(numbers.Length / 3), .. numbers.SelectMany(Big)]));
        const int Second = 48_000, One = 0x1_0000;
        var two = Edits(Second / 2, Second / 2, One, Second / 2, 2 * Second, One);
        var first = Edits(Second, 0, One);
        foreach (var edits in (byte[][])[two, first])
        {
            Assert.Equal(1, RecordingTests.Done(Mp4(packets, table, edits: edits)).Duration.TotalSeconds, 0.001);
            Refused(Mp4(packets, table, turn: 40, edits: edits));                                               // some are of another kind
            Refused(Mp4([.. packets[..9], [], [], [], .. packets[9..]], table, edits: edits));                  // some are empty
            Refused(Mp4(packets, table, edits: edits, longer: 48));                                             // the table says that they last longer
        }
        // The sum of the times is right, but half a second into the sound the table is a third of a second ahead of it, and later it waits.
        byte[] uneven = Box("stts"u8, [0, 0, 0, 0, .. Big(3), .. Big(32), .. Big(2048), .. Big(64), .. Big(512), .. Big(46), .. Big(1024)]);
        Refused(Mp4(packets, table, edits: Edits(32_768, 0, One, 16_384, 98_304, One), times: uneven));
        Refused(Mp4(packets, table, edits: Edits(Second, 0, One), times: Box("stts"u8, [0, 0, 0, 0, .. Big(1), .. Big(100), .. Big(1024)]))); // and not even for all
        // A list that is cut off or has more entries than there are.
        Refused(Mp4(packets, table, edits: Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, .. Big(1), .. Big(Second), .. Big(0)]))));
        Refused(Mp4(packets, table, edits: Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, .. Big(2), .. Big(Second), .. Big(0), .. Big(One)]))));
        // Only silence before the sound, or a list that says it is longer than its box.
        Refused(Mp4(packets, table, edits: Edits(Second, -1, One)));
        var longer = Edits(Second, 0, One);
        longer[11]++;
        Refused(Mp4(packets, table, edits: longer));
        Refused(Mp4(packets, table, edits: Edits(Second, 0, One), longer: -1024)); // a table by which nothing lasts
        // At 16 kHz four packets are a quarter of a second, and a table by which nothing lasts must not make padding of them.
        var slow = Description("tone.m4a");
        slow[slow.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x05, 0x80, 0x80, 0x80]) + 5] = 0x14; // AAC-LC, 16 kHz
        slow[slow.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x05, 0x80, 0x80, 0x80]) + 6] = 0x08;
        Assert.True(RecordingInfo.TryRead(Mp4(packets[..20], slow, edits: Edits(3 * 16_384, 3 * 1024, One), longer: -1024), out var info)); // no decoder takes packets of 48 kHz for this
        Assert.Equal(16_384 / 16_000.0, info.Duration.TotalSeconds, 0.001);
        Assert.True(RecordingInfo.TryRead(Mp4(packets[..3], slow, edits: Edits(3 * 512, 0, One), longer: -1024), out info)); // even when that is all there is
        Assert.InRange(info.Duration.TotalSeconds, 0, 0.1);
        // The size of the track is wrong, so the list behind its sound lies outside. And a name with the same letters is no list.
        foreach (var name in (string[])["Sound", "Ekstraklasa"])
        {
            byte[] title = Box("udta"u8, Box("name"u8, System.Text.Encoding.ASCII.GetBytes(name)));
            var outside = EditsLast(Mp4(packets, table, edits: [.. first, .. title]));
            Assert.Equal(1, RecordingTests.Done(outside).Duration.TotalSeconds, 0.001);
            var size = outside.AsSpan().IndexOf("trak"u8) - 4;
            BinaryPrimitives.WriteInt32BigEndian(outside.AsSpan(size), outside.AsSpan().IndexOf("edts"u8) - 4 - size);
            Refused(outside);
        }
        Same(Mp4(packets, table, edits: Box("udta"u8, Box("name"u8, "Vogelstimmen im Wald"u8))), packets.Count * 1024 / 48_000.0, 0.001, complete: true);
        // The clock of a phone runs half a percent slower than its microphone, and the list says that all is to be played.
        List<byte[]> many = [.. Enumerable.Repeat(packets, 10).SelectMany(p => p)];
        Same(Mp4(many, table, edits: Edits(many.Count * 1019 - 1024, 1024, One), longer: -5), (many.Count - 1) * 1024 / 48_000.0, 0.001, complete: true);
        // A file that was cut off while it was sent.
        var sent = Mp4(packets, table, edits: Edits(140 * 1024, 1024, One));
        Same(sent[..(sent.Length * 2 / 3)], complete: false);
        // The header of Opus asks for half a second to be dropped. What is to be played still ends after the first second.
        var opus = Description("tone-opus.mp4");
        BinaryPrimitives.WriteUInt16BigEndian(opus.AsSpan(opus.AsSpan().IndexOf("dOps"u8) + 6), 24_000);
        var sounds = Packets("tone-opus.mp4");
        Same(Mp4(sounds, opus, edits: Edits(Second, 0, One), times: Box("stts"u8, [0, 0, 0, 0, .. Big(1), .. Big(sounds.Count), .. Big(960)])), 0.5, 0.001);
        // Fragments say when they begin.
        Same(Fragments(Edits(0, 0, One)), 3.029, 0.001, complete: true);
        Same(Fragments(Edits(1000, 0, One)), 1, 0.001, complete: true);
        var silent = Timeless(Fragments(Edits(3029, 0, One))); // or do not
        Same(silent, 3.029, 0.001, complete: true);
        // Then only its number tells that a fragment is lost and that the last one is not what the list wants to be played.
        Assert.True(RecordingInfo.TryRead(WithoutTheSecond(Timeless(Samples.File("tone-fragments.mp4"))), out var rest));
        Refused(WithoutTheSecond(Timeless(Fragments(Edits((int)rest.Duration.TotalMilliseconds, 0, One)))));
        // The same when the name of the second one is damaged, or of what is in it.
        foreach (var name in (string[])["moof", "traf", "trun", "tfhd", "mfhd"])
        {
            var hidden = Timeless(Fragments(Edits((int)rest.Duration.TotalMilliseconds, 0, One)));
            var second = hidden.AsSpan().IndexOf("moof"u8) + 4;
            second += hidden.AsSpan(second).IndexOf("moof"u8);
            hidden[second + hidden.AsSpan(second).IndexOf(System.Text.Encoding.ASCII.GetBytes(name))] ^= 1;
            Refused(hidden);
        }
        // A piece of something live begins with any number, and its clock says that nothing is lost.
        var live = Fragments(Edits(3029, 0, One));
        for (var at = 0; live.AsSpan(at).IndexOf("mfhd"u8) is var next and >= 0; at += 4) live[(at += next) + 11] += 41;
        Same(live, 3.029, 0.001, complete: true);
        Refused(Timeless(live));
        static byte[] Timeless(byte[] file)
        {
            while (file.AsSpan().IndexOf("tfdt"u8) is var at and > 0) "free"u8.CopyTo(file.AsSpan(at));
            return file;
        }
        static byte[] WithoutTheSecond(byte[] file)
        {
            var one = file.AsSpan().IndexOf("moof"u8) - 4;
            var two = one + 8 + file.AsSpan(one + 8).IndexOf("moof"u8) - 4;
            var three = two + 8 + file.AsSpan(two + 8).IndexOf("moof"u8) - 4;
            return [.. file[..two], .. file[three..]];
        }
        static byte[] Fragments(byte[] edits)
        {
            var file = Samples.File("tone-fragments.mp4");
            var (movie, track) = (file.AsSpan().IndexOf("moov"u8) - 4, file.AsSpan().IndexOf("trak"u8) - 4);
            file = [.. file[..(track + 8)], .. edits, .. file[(track + 8)..]];
            foreach (var box in (int[])[movie, track]) BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(box), BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(box)) + edits.Length);
            return file;
        }

        // The last packet may be as short in the table as the sound in it. It is long at 8 kHz, but nothing was cut out.
        byte[] shorter = Box("stts"u8, [0, 0, 0, 0, .. Big(2), .. Big(packets.Count - 1), .. Big(1024), .. Big(1), .. Big(128)]);
        Same(Mp4(packets, table, edits: Edits((packets.Count - 2) * 1024 + 128, 1024, One), times: shorter), ((packets.Count - 2) * 1024 + 128) / 48_000.0, 0.0001, complete: true);
        Same(Mp4(packets, table, edits: Edits(3 * 1024, 1024, One, 3 * 1024, 5 * 1024, One), times: shorter), 6 * 1024 / 48_000.0, 0.0001, complete: true);
        // The same faults without anything cut out are only faults. The padding at the end is no cut.
        var all = Edits(packets.Count * 1024 - 1500, 1024, One);
        Same(Mp4([.. packets[..9], [], .. packets[9..]], table, edits: all), (packets.Count * 1024 - 1500) / 48_000.0, complete: false, tolerance: 0.03);
        Same(Mp4(packets, table, edits: Edits(packets.Count * (1024 + 48) - 1500, 1024, One), longer: 48), (packets.Count * 1024 - 1500) / 48_000.0, tolerance: 0.03);

        Refused(Mp4(packets, table, edits: Edits(Second, 0, One / 2, Second, 2 * Second, One)));                 // half as fast, so half as much of it
        Refused(Mp4(packets, table, edits: Edits(Second, 0, 2 * One)));
    }

    [Fact]
    public void Joined_files_keep_their_end_and_a_lost_fragment_does_not_bring_back_what_was_cut_out()
    {
        var packets = Packets("tone.m4a");
        var table = Description("tone.m4a");
        // Three recordings one after another. The last packet of the first two counts only for the little sound in it.
        byte[] times = Box("stts"u8, [0, 0, 0, 0, .. Big(5), .. Big(29), .. Big(1024), .. Big(1), .. Big(128), .. Big(29), .. Big(1024), .. Big(1), .. Big(128), .. Big(30), .. Big(1024)]);
        Assert.True(RecordingInfo.TryRead(Mp4(packets[..90], table, edits: Edits(90_368, 0), times: times), out var info));
        Assert.Equal(90 * 1024 / 48_000.0, info.Duration.TotalSeconds, 0.001);

        // Six fragments of three packets at 16 kHz, where a packet is long. The list keeps fifteen, and the first fragment is lost.
        var slow = (byte[])table.Clone();
        var at = slow.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x05, 0x80, 0x80, 0x80]);
        (slow[at + 5], slow[at + 6]) = (0x14, 0x08); // AAC-LC, 16 kHz
        var (movie, pieces) = InFragments(packets[..18], slow, Edits(15 * 3072, 0), size: 3, turns: 3072);
        Assert.True(RecordingInfo.TryRead([.. movie, .. pieces.SelectMany(p => p)], out info));
        Assert.Equal(15 * 1024 / 16_000.0, info.Duration.TotalSeconds, 0.001);
        Assert.False(RecordingInfo.TryRead([.. movie, .. pieces[1..].SelectMany(p => p)], out _));

        // The header of the second fragment says that it goes on to the end, so the packets seem to belong to it.
        (movie, pieces) = InFragments(packets[..62], table, Edits(49 * 1024, 0), clock: false);
        pieces[1][8 + 3] = 0;
        Assert.False(RecordingInfo.TryRead([.. movie, .. pieces.SelectMany(p => p)], out _));

        static byte[] Edits(int length, int start) => Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, .. Big(1), .. Big(length), .. Big(start), .. Big(0x1_0000)]));
    }

    /// <summary>
    /// Everything that was cut out is a tone here and what stays is silence, so a tone in the result is sound that came back. One to three
    /// bytes of the index are damaged at random, or a fragment is lost. The edit list itself, its name and the two time scales are left
    /// alone, because without them nobody can know what was cut out, and so are the sizes and places of the packets: with those wrong the
    /// decoder makes noise of its own.
    /// </summary>
    [Fact]
    public void What_was_cut_out_stays_out_whatever_breaks()
    {
        var files = CutOut();
        var seconds = double.TryParse(Environment.GetEnvironmentVariable("TAKT_FUZZ"), out var given) ? given : 3;
        var seed = given > 0 ? Environment.TickCount : 1;
        var random = new Random(seed);
        var clock = Stopwatch.GetTimestamp();
        int count = 0, played = 0;
        for (; Stopwatch.GetElapsedTime(clock).TotalSeconds < seconds; count++)
        {
            var (whole, pieces) = files[count % files.Length];
            var file = (byte[])whole.Clone();
            var lost = count >= files.Length && random.Next(3) == 0;
            if (lost) file = [.. file, .. pieces.Where(_ => random.Next(4) > 0).SelectMany(p => p)];
            else file = [.. file, .. pieces.SelectMany(p => p)];
            var spared = Spared(file);
            var places = Enumerable.Range(0, file.Length).Where(i => !spared[i]).ToArray();
            // Without a clock only one fault can be noticed: the number of a fragment tells that another one is lost, unless it is damaged too.
            var single = count % files.Length == files.Length - 1;
            for (var i = count < files.Length || (single && lost) ? 0 : single ? 1 : random.Next(1, 4); i > 0; i--)
            {
                ref var value = ref file[places[random.Next(places.Length)]];
                value = random.Next(3) switch { 0 => (byte)(value ^ 1 << random.Next(8)), 1 => 0, _ => (byte)random.Next(256) };
            }
            var loud = Loud(file);
            if (count < files.Length && count != 2 && !single) Assert.NotNull(loud);
            if (loud is null) continue;
            played++;
            if (loud <= 0.12) continue;
            if (Environment.GetEnvironmentVariable("TAKT_KEEP") is { Length: > 0 } folder) File.WriteAllBytes(Path.Combine(folder, $"back-{count}.mp4"), file);
            Assert.Fail($"{loud} s of what was cut out came back, file {count} of kind {count % files.Length}, bytes {string.Join(", ", Enumerable.Range(0, Math.Min(file.Length, whole.Length)).Where(i => file[i] != whole[i]).Select(i => $"{i}: {whole[i]:X2} to {file[i]:X2}"))}");
        }
        Note($"{count} files, {played} of them played, seed {seed}");
        Assert.InRange(played, count / 50, count);
    }

    /// <summary>The same, but one fault after another instead of at random: every byte of the index in a few ways, and every fragment lost.</summary>
    [Fact]
    public void One_fault_never_brings_back_what_was_cut_out()
    {
        var files = CutOut();
        // Without the list everything is played, so a test that hears nothing then is deaf.
        foreach (var (whole, pieces) in files)
        {
            byte[] bare = [.. whole, .. pieces.SelectMany(p => p)];
            "free"u8.CopyTo(bare.AsSpan(bare.AsSpan().IndexOf("edts"u8)));
            "free"u8.CopyTo(bare.AsSpan(bare.AsSpan().IndexOf("elst"u8)));
            Assert.InRange(Loud(bare) ?? 0, 0.2, 1.6);
        }
        var all = Environment.GetEnvironmentVariable("TAKT_FUZZ") is { Length: > 0 };
        List<string> back = [];
        var count = 0;
        Parallel.For(0, files.Length, new() { MaxDegreeOfParallelism = 4 }, kind =>
        {
            var (whole, pieces) = files[kind];
            void Check(byte[] file, string what)
            {
                Interlocked.Increment(ref count);
                if (Loud(file) is > 0.12 and var loud) lock (back) back.Add($"{loud} s, kind {kind}, {what}");
            }
            for (var i = 0; i < pieces.Length; i++) Check([.. whole, .. pieces.Where((_, at) => at != i).SelectMany(p => p)], $"without fragment {i}");
            byte[] file = [.. whole, .. pieces.SelectMany(p => p)];
            var spared = Spared(file);
            // What stands before the fragments takes longer than the rest of the tests together, so it waits for the long run.
            for (var at = all ? 0 : whole.Length; at < file.Length; at++)
            {
                if (spared[at]) continue;
                var was = file[at];
                foreach (var value in Enumerable.Range(0, 8).Select(bit => (byte)(was ^ 1 << bit)).Append((byte)0).Append((byte)255).Where(v => v != was).Distinct())
                {
                    file[at] = value;
                    Check(file, $"byte {at}: {was:X2} to {value:X2}");
                }
                file[at] = was;
            }
        });
        Note($"{count} files, {back.Count} of them wrong");
        Assert.True(back.Count == 0, string.Join("\n", back.Take(40)));
    }

    /// <summary>Files in which everything that was cut out is a tone and what stays is silence, and the fragments that belong behind them.</summary>
    private static (byte[] File, byte[][] Pieces)[] CutOut()
    {
        byte[] nothing = [0x00, 0xC8, 0x00, 0x80, 0x23, 0x80]; // a packet of AAC with silence
        var loud = Packets("tone.m4a")[34..69]; // the sample has pauses, and what comes back in one would not be heard
        List<byte[]> tone = [.. loud, .. loud];
        var table = Description("tone.m4a");
        byte[] Edits(params int[] numbers) => Box("edts"u8, Box("elst"u8, [0, 0, 0, 0, .. Big(numbers.Length / 3), .. numbers.SelectMany(Big)]));
        var quiet = Enumerable.Repeat(nothing, 50).ToList();
        var end = Edits(48 * 1024, 1024, 0x1_0000);
        var middle = Edits(48 * 1024, 1024, 0x1_0000, 48 * 1024, 121 * 1024, 0x1_0000);
        return
        [
            (Mp4([.. quiet, .. tone], table, edits: end), []),
            (Mp4([.. quiet, .. tone, .. quiet], table, edits: middle), []),
            (Mp4([.. quiet, .. tone, .. quiet], table, turn: 60, edits: end), []),
            (EditsLast(Mp4([.. quiet, .. tone], table, edits: end)), []),
            InFragments([.. quiet, .. tone], table, end),
            InFragments([.. quiet, .. tone, .. quiet], table, middle),
            InFragments([.. quiet, .. tone[..12]], table, end, clock: false), // refused as it is, but with a fragment less it looks as if nothing was cut
        ];
    }

    /// <summary>How many seconds of the result are a tone, or nothing when the file is refused.</summary>
    private static double? Loud(byte[] file) => Recording.Process(file, new() { SampleRate = 48_000 }) is RecordingResult.Done done
        ? Samples.Sound(done).Chunk(480).Count(c => c.Average(s => (double)s * s) > 300.0 * 300) / 100.0 : null;

    /// <summary>Only the index is to be damaged, without what cannot be missed or would only make noise.</summary>
    private static bool[] Spared(byte[] file)
    {
        var spared = new bool[file.Length];
        for (var at = 0; at + 8 <= file.Length;)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            if (file.AsSpan(at + 4, 4).SequenceEqual("mdat"u8)) spared.AsSpan(at, size).Fill(true);
            at += size;
        }
        Spare("edts"u8, 4); Spare("elst"u8, 1000); Spare("mvhd"u8, 1000); Spare("mdhd"u8, 1000);
        foreach (var name in (string[])["stsz", "stco", "stsc", "trun", "tfhd"]) Spare(System.Text.Encoding.ASCII.GetBytes(name), 1000, 4);
        return spared;

        // From the name on, or from the size before it, to the end of the box.
        void Spare(ReadOnlySpan<byte> name, int most, int before = 0)
        {
            for (var at = 0; file.AsSpan(at).IndexOf(name) is var next and >= 0; at += next + 4)
                spared.AsSpan(at + next - before, Math.Min(most, BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at + next - 4)) - 4) + before).Fill(true);
        }
    }

    [Fact]
    public void Packets_of_another_kind_in_a_fragment_are_left_out()
    {
        var file = Samples.File("tone-fragments.mp4");
        Assert.True(RecordingInfo.TryRead(file, out var whole) && whole.Complete);
        // The first fragment says that its packets are of the second kind, which nobody described.
        var about = file.AsSpan().IndexOf("tfhd"u8) - 4;
        var fragment = file.AsSpan().IndexOf("moof"u8) - 4;
        var part = file.AsSpan().IndexOf("traf"u8) - 4;
        var more = (byte[])[.. file[..(about + 16)], .. Big(2), .. file[(about + 16)..]];
        more[about + 11] |= 2;
        foreach (var box in (int[])[about, part, fragment]) BinaryPrimitives.WriteInt32BigEndian(more.AsSpan(box), BinaryPrimitives.ReadInt32BigEndian(more.AsSpan(box)) + 4);
        Assert.True(RecordingInfo.TryRead(more, out var info));
        Assert.False(info.Complete);
        Assert.InRange(info.Duration.TotalSeconds, 0.1, whole.Duration.TotalSeconds - 0.1);
    }

    [Fact]
    public void Stereo_after_mono_stays_stereo()
    {
        var left = new byte[44 + 48_000 * 4];
        Samples.WavHeader(left, 48_000, channels: 2);
        for (var i = 0; i < 48_000; i++) BinaryPrimitives.WriteInt16LittleEndian(left.AsSpan(44 + i * 4), (short)(8000 * Math.Sin(i * 0.05)));
        var stereo = RecordingTests.Done(left, new() { Output = RecordingOutput.Opus, Channels = 2, Bitrate = 128_000 }).Bytes;
        var mono = Samples.File("tone-opus.ogg");
        var both = RecordingTests.Done([.. mono, .. mono, .. stereo], new() { Channels = 2, SampleRate = 48_000 });
        Assert.Equal((2, true), (both.Source.Channels, both.Complete));
        var sound = Samples.Sound(both)[^(2 * 40_000)..^(2 * 8_000)];
        var power = new double[2];
        for (var i = 0; i < sound.Length; i++) power[i & 1] += sound[i] * (double)sound[i];
        Assert.InRange(power[1] / power[0], 0, 0.01);
        Assert.Equal(RecordingTests.Done(mono).LoudestDb, RecordingTests.Done([.. mono, .. stereo]).LoudestDb, 0.3); // and mono is as loud as before
    }

    [Fact]
    public void Sound_that_spells_a_tag_is_no_tag()
    {
        // One block of 63 bare samples, of which the first spell "TAG" exactly 128 bytes before the end.
        var file = Flac(8_000, 1, [0]);
        byte[] block = [0xFF, 0xF8, 0x60, 0x08, 0, 62];
        block = [.. block, (byte)Sum(block, 8, 0x07), 0x02, .. "TAG"u8, .. new byte[123]];
        var sum = Sum(block, 16, 0x8005);
        block = [.. block, (byte)(sum >> 8), (byte)sum];
        byte[] info = [.. file[..20], 0, 0, .. file[22..42]];
        info[21] = 0xF0; // 16 bits
        Assert.True("TAG"u8.SequenceEqual(block.AsSpan(block.Length - 128, 3)));
        Same([.. info, .. block], 63 / 8000.0, 0.0001, complete: true);
        Same([.. info, .. block, .. "TAG"u8, .. new byte[125]], 63 / 8000.0, 0.0001, complete: true);
    }

    [Theory, InlineData("tone-flac.ogg", "stereo-flac.ogg"), InlineData("tone-vorbis.ogg", "stereo-vorbis.ogg")]
    public void Ogg_that_goes_on_with_other_channels_ends_there_and_says_so(string first, string second)
    {
        Same(Samples.File(second), 0.5, 0.001, complete: true);
        Same([.. Samples.File(first), .. Samples.File(second)], 3.002, 0.001, complete: false);
    }

    [Fact]
    public void Flac_in_ogg_that_goes_on_with_more_bits_ends_there_and_says_so()
    {
        Same(Samples.File("deep-flac.ogg"), 0.08, 0.001, complete: true);
        Same([.. Samples.File("tone-flac.ogg"), .. Samples.File("deep-flac.ogg")], 3.002, 0.001, complete: false);
        Assert.IsType<RecordingResult.Rejected>(Recording.Process((byte[])[.. Samples.File("tone-flac.ogg"), .. Samples.File("deep-flac.ogg")], limits: new() { AcceptIncomplete = false }));
    }

    [Fact]
    public void A_lost_fragment_of_one_packet_is_noticed_too()
    {
        // As FFmpeg writes them with frag_every_frame. The clock of the file goes 21 ms ahead.
        var (movie, pieces) = InFragments(Packets("tone.m4a"), Description("tone.m4a"), [], size: 1);
        Same([.. movie, .. pieces.SelectMany(p => p)], 142 * 1024 / 48_000.0, 0.001, complete: true);
        Same([.. movie, .. pieces.Where((_, i) => i != 70).SelectMany(p => p)], 141 * 1024 / 48_000.0, 0.001, complete: false);
    }

    [Fact]
    public void A_lost_fragment_makes_a_recording_incomplete_when_its_number_and_the_clock_say_so()
    {
        var file = Samples.File("tone-fragments.mp4");
        var starts = new List<int>();
        for (var at = 0; file.AsSpan(at).IndexOf("moof"u8) is var next and >= 0; at = starts[^1] + 8) starts.Add(at + next - 4);
        Same(file, 142 * 1024 / 48_000.0, 0.001, complete: true);
        Same([.. file[..starts[1]], .. file[starts[2]..]], 118 * 1024 / 48_000.0, 0.001, complete: false);
        // One of the two alone is no proof. The clock goes on when somebody pauses, and numbers are missing where a track was removed.
        var numbers = file.ToArray();
        foreach (var start in starts.Skip(2)) numbers[start + 8 + 15] += 3;
        Same(numbers, 142 * 1024 / 48_000.0, 0.001, complete: true);
        var clock = file.ToArray();
        foreach (var start in starts.Skip(2)) clock[start + clock.AsSpan(start).IndexOf("tfdt"u8) + (clock[start + clock.AsSpan(start).IndexOf("tfdt"u8) + 4] == 1 ? 13 : 9)] += 1;
        Same(clock, 142 * 1024 / 48_000.0, 0.001, complete: true);
    }

    [Theory, InlineData(4), InlineData(8), InlineData(16)]
    public void Sizes_of_packets_may_be_written_short(int bits)
    {
        List<byte[]> packets = [.. Enumerable.Range(0, 51).Select(i => i % 3 == 0 ? Silence : [.. Silence, 0xFF])];
        var file = Mp4(packets, Description("tone-opus.mp4"));
        var expected = RecordingTests.Done(file).Bytes;
        var at = file.AsSpan().IndexOf("stsz"u8);
        "stz2"u8.CopyTo(file.AsSpan(at));
        file.AsSpan(at + 8, 4).Clear();
        file[at + 11] = (byte)bits;
        var sizes = file.AsSpan(at + 16, 4 * packets.Count);
        sizes.Clear();
        for (var i = 0; i < packets.Count; i++)
            if (bits == 4) sizes[i / 2] |= (byte)(packets[i].Length << (i % 2 == 0 ? 4 : 0));
            else sizes[bits / 8 * (i + 1) - 1] = (byte)packets[i].Length;
        Same(file, complete: true);
        Assert.Equal(expected, RecordingTests.Done(file).Bytes);
        file[at + 11] = 12;
        Assert.False(RecordingInfo.TryRead(file, out _));
    }

    [Fact]
    public void Aac_that_lists_its_channels_one_by_one_is_read()
    {
        var file = Samples.File("stereo-pce.m4a");
        Same(file, 1, 0.001, complete: true);
        var done = RecordingTests.Done(file);
        Assert.Equal((RecordingCodec.Aac, 2, 48_000), (done.Source.Codec, done.Source.Channels, done.Source.SampleRate));
        Assert.Equal(RecordingTests.Done(Samples.File("tone.wav")).LoudestDb - 3, done.LoudestDb, 0.5); // FFmpeg takes 3 dB off when it makes two channels of one
    }

    [Fact]
    public void He_aac_is_said_to_have_the_rate_that_comes_out()
    {
        Assert.True(RecordingInfo.TryRead(Samples.File("tone-apple-he.m4a"), out var info));
        Assert.Equal(48_000, info.SampleRate);
        Assert.Equal(48_000, RecordingTests.Done(Samples.File("tone-apple-he.m4a"), new() { SampleRate = null }).SampleRate);
    }

    [Fact]
    public void A_track_that_is_switched_off_in_matroska_is_not_the_recording()
    {
        // One second in mono, then a second and a half in stereo.
        var file = Samples.File("two-tracks.mkv");
        Tells(file, 1, 1);
        var flags = new List<int>();
        for (var at = 0; file.AsSpan(at).IndexOf("A_OPUS"u8) is var next and >= 0; at = flags[^1] + 6) flags.Add(at + next);
        Assert.Equal(2, flags.Count);
        var flag = file.AsSpan(0, flags[0]).LastIndexOf((ReadOnlySpan<byte>)[0x88, 0x81, 0]); // "not the default" becomes "off"
        file[flag] = 0xB9;
        Tells(file, 2, 1.5);
        "XX"u8.CopyTo(file.AsSpan(flags[0] + 2));
        Tells(file, 2, 1.5);
        file[flag + 2] = 1;
        Assert.False(RecordingInfo.TryRead(file, out _));
        "OP"u8.CopyTo(file.AsSpan(flags[0] + 2));
        Tells(file, 1, 1);

        static void Tells(byte[] file, int channels, double seconds)
        {
            Same(file, seconds, 0.01, complete: true);
            Assert.Equal(channels, RecordingTests.Done(file).Source.Channels);
        }
    }

    /// <summary>What is measured has to be what comes out.</summary>
    private static void Same(byte[] file, double? seconds = null, double tolerance = 0.1, bool? complete = null)
    {
        var known = RecordingInfo.TryRead(file, out var info);
        var clock = Stopwatch.GetTimestamp();
        var result = Recording.Process(file);
        Note($"{file.Length} bytes, measured {(known ? $"{info.Duration.TotalSeconds:F3} s, complete {info.Complete}" : "nothing")}, {Tell(result)}, {Stopwatch.GetElapsedTime(clock).TotalSeconds:F1} s of work");
        Assert.True(known);
        var done = Assert.IsType<RecordingResult.Done>(result);
        Assert.Equal(info.Duration.TotalSeconds, done.Duration.TotalSeconds, 0.1);
        if (seconds is { } expected) Assert.Equal(expected, done.Duration.TotalSeconds, tolerance);
        if (complete is { } whole) Assert.Equal((whole, whole), (info.Complete, done.Complete));
    }

    private static readonly byte[] Silence = [0x18, 0xFF, 0xFE]; // 60 ms of Opus

    private static byte[] Id3(int size) => [.. "ID3"u8, 4, 0, 0, (byte)(size >> 21 & 127), (byte)(size >> 14 & 127), (byte)(size >> 7 & 127), (byte)(size & 127), .. new byte[size]];

    /// <summary>The frames of an MP3 alone, without tags and without the Xing frame.</summary>
    private static byte[] Bare(byte[] file)
    {
        var sync = file.AsSpan(Xing(file)).IndexOf((ReadOnlySpan<byte>)[0xFF, 0xFB]);
        return file[(Xing(file) + sync)..];
    }

    private static int Xing(byte[] file) => Math.Max(file.AsSpan(0, 500).IndexOf("Xing"u8), file.AsSpan(0, 500).IndexOf("Info"u8));

    private static int PageAt(byte[] file, int wanted)
    {
        var at = 0;
        for (; wanted > 0 && at < file.Length; wanted--)
        {
            var size = 27 + file[at + 26];
            for (var i = 0; i < file[at + 26]; i++) size += file[at + 27 + i];
            at += size;
        }
        return at;
    }

    /// <summary>The two header pages of an Opus stream.</summary>
    private static byte[] Start(int serial, byte channels = 1) =>
        [.. Page(serial, 2, 0, 0, [.. "OpusHead"u8, 1, channels, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0]), .. Page(serial, 0, 0, 1, [.. "OpusTags"u8, 0, 0, 0, 0, 0, 0, 0, 0])];

    private static byte[] Page(int serial, int flags, long position, int number, params byte[][] packets)
    {
        byte[] page = [.. "OggS"u8, 0, (byte)flags, .. new byte[20], (byte)packets.Length, .. packets.Select(p => (byte)p.Length), .. packets.SelectMany(p => p)];
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), position);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(14), serial);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(18), number);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Takt.Containers.Ogg.Checksum(page));
        return page;
    }

    private static void Note(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private static string Tell(RecordingResult result) => result is RecordingResult.Done done ? $"done {done.Duration.TotalSeconds:F3} s, complete {done.Complete}" : result.ToString();

    // Building

    /// <summary>One fragment with many runs of packets of one byte, all of which start at the first byte of the file.</summary>
    private static byte[] SharedFragments(int packets, int runs)
    {
        var start = Samples.File("tone-fragments.mp4");
        var end = start.AsSpan().IndexOf("moof"u8) - 4;
        var id = start.AsSpan(start.AsSpan().IndexOf("tkhd"u8) + 16, 4);
        byte[] about = Box("tfhd"u8, [0, 0, 0, 0x11, .. id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]); // packets of one byte, places counted from 0
        var run = Box("trun"u8, [0, 0, 0, 1, .. Big(packets), 0, 0, 0, 0]);
        var fragment = Box("moof"u8, Box("traf"u8, [.. about, .. Enumerable.Repeat(run, runs).SelectMany(b => b)]));
        return [.. start[..end], .. fragment, .. Box("mdat"u8, new byte[packets])];
    }

    /// <summary>An index with many groups of packets of one byte, all of which start at the first byte of the file.</summary>
    private static byte[] SharedGroups(int packets, int groups)
    {
        var table = Box("stbl"u8, [.. Description("tone.m4a"), .. Box("stsz"u8, [0, 0, 0, 0, 0, 0, 0, 1, 0xFF, 0xFF, 0xFF, 0xFF]),
            .. Box("stsc"u8, [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, .. Big(packets), 0, 0, 0, 1]), .. Box("stco"u8, [0, 0, 0, 0, .. Big(groups), .. new byte[4 * groups]])]);
        return [.. Movie(table), .. Box("mdat"u8, new byte[packets])];
    }

    /// <summary>The box that describes the sound in one of the samples.</summary>
    private static byte[] Description(string name) => Find(Samples.File(name), "stsd"u8);

    private static byte[] Find(byte[] file, ReadOnlySpan<byte> name)
    {
        var at = file.AsSpan().IndexOf(name) - 4;
        return file[at..(at + BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at)))];
    }

    /// <summary>The packets of a sample, which lie there one after another.</summary>
    private static List<byte[]> Packets(string name)
    {
        var file = Samples.File(name);
        var sizes = Find(file, "stsz"u8);
        var at = BinaryPrimitives.ReadInt32BigEndian(Find(file, "stco"u8).AsSpan(16));
        var packets = new List<byte[]>();
        for (var i = 20; i < sizes.Length; i += 4)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(sizes.AsSpan(i));
            packets.Add(file[at..(at + size)]);
            at += size;
        }
        return packets;
    }

    /// <summary>An MP4 with these packets in one group, or in two of which the second has the second description.</summary>
    private static byte[] Mp4(List<byte[]> packets, byte[] description, int? turn = null, byte[]? edits = null, int longer = 0, byte[]? times = null)
    {
        byte[] Whole(int place) => Movie(Box("stbl"u8, [.. description, .. times ?? Box("stts"u8, [0, 0, 0, 0, .. Big(1), .. Big(packets.Count), .. Big(1024 + longer)]),
            .. Box("stsz"u8, [0, 0, 0, 0, 0, 0, 0, 0, .. Big(packets.Count), .. packets.SelectMany(p => Big(p.Length))]),
            .. turn is { } count ? Box("stsc"u8, [0, 0, 0, 0, .. Big(2), .. Big(1), .. Big(count), .. Big(1), .. Big(2), .. Big(packets.Count - count), .. Big(2)])
                : Box("stsc"u8, [0, 0, 0, 0, .. Big(1), .. Big(1), .. Big(packets.Count), .. Big(1)]),
            .. turn is { } first ? Box("stco"u8, [0, 0, 0, 0, .. Big(2), .. Big(place), .. Big(place + packets.Take(first).Sum(p => p.Length))])
                : Box("stco"u8, [0, 0, 0, 0, .. Big(1), .. Big(place)])]), edits);
        return [.. Whole(Whole(0).Length + 8), .. Box("mdat"u8, [.. packets.SelectMany(p => p)])];
    }

    /// <summary>
    /// The same packets as two tracks with these descriptions, both in one group of alternatives. The first can be switched off, or say
    /// that the second is the same sound in a simpler codec.
    /// </summary>
    private static byte[] TwoTracks(byte[] first, byte[] second, byte group = 0, bool falls = false, bool off = false, bool preview = false)
    {
        var (one, two) = (Mp4(Packets("tone.m4a"), first), Mp4(Packets("tone.m4a"), second));
        byte[] says = falls ? Box("tref"u8, Box("fall"u8, Big(2))) : [];
        byte[] Track(byte[] file, int more, bool isFirst)
        {
            var track = Find(file, "trak"u8);
            track[8 + 8 + 35] = group;
            if (isFirst && off) track[8 + 8 + 3] = 6;
            if (isFirst && preview) track[8 + 8 + 3] = 5;
            if (!isFirst) track[8 + 8 + 15] = 2;
            var place = track.AsSpan().IndexOf("stco"u8) + 12;
            BinaryPrimitives.WriteInt32BigEndian(track.AsSpan(place), BinaryPrimitives.ReadInt32BigEndian(track.AsSpan(place)) + more);
            return isFirst ? Box("trak"u8, [.. track[8..], .. says]) : track;
        }
        var length = Find(two, "trak"u8).Length + says.Length;
        var movie = Find(one, "moov"u8);
        var start = movie.AsSpan().IndexOf("trak"u8) - 4;
        return [.. Find(one, "ftyp"u8), .. Box("moov"u8, [.. movie[8..start], .. Track(one, length, true), .. Track(two, length, false)]), .. Find(one, "mdat"u8)];
    }

    private static (byte[] Movie, byte[][] Pieces) InFragments(List<byte[]> packets, byte[] table, byte[] edits, bool clock = true, int size = 20, int turns = 1024)
    {
        var pieces = packets.Chunk(size).Select((some, i) =>
        {
            byte[] Whole(int place) => Box("moof"u8, [.. Box("mfhd"u8, [0, 0, 0, 0, .. Big(i + 1)]), .. Box("traf"u8, [.. Box("tfhd"u8, [0, 2, 0, 0, .. Big(1)]),
                .. Box(clock ? "tfdt"u8 : "free"u8, [0, 0, 0, 0, .. Big(i * size * turns)]), .. Box("trun"u8, [0, 0, 2, 1, .. Big(some.Length), .. Big(place), .. some.SelectMany(p => Big(p.Length))])])]);
            return (byte[])[.. Whole(Whole(0).Length + 8), .. Box("mdat"u8, [.. some.SelectMany(p => p)])];
        }).ToArray();
        var empty = Box("stbl"u8, [.. table, .. Box("stts"u8, new byte[8]), .. Box("stsz"u8, new byte[12]), .. Box("stsc"u8, new byte[8]), .. Box("stco"u8, new byte[8])]);
        return (Movie(empty, edits, extends: true), pieces);
    }

    /// <summary>The same file with the edit list behind the sound of its track instead of before it.</summary>
    private static byte[] EditsLast(byte[] file)
    {
        var (edits, media) = (Find(file, "edts"u8), Find(file, "mdia"u8));
        var at = file.AsSpan().IndexOf("edts"u8) - 4;
        return [.. file[..at], .. media, .. edits, .. file[(at + edits.Length + media.Length)..]];
    }

    private static byte[] Movie(byte[] table, byte[]? edits = null, bool extends = false)
    {
        byte[] scale = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. Big(48_000), 0, 0, 0, 0, 0, 0, 0, 0];
        var media = Box("mdia"u8, [.. Box("mdhd"u8, scale), .. Box("hdlr"u8, [0, 0, 0, 0, 0, 0, 0, 0, .. "soun"u8, .. new byte[13]]), .. Box("minf"u8, [.. Box("smhd"u8, new byte[8]),
            .. Box("dinf"u8, Box("dref"u8, [0, 0, 0, 0, .. Big(1), .. Box("url "u8, [0, 0, 0, 1])])), .. table])]);
        var track = Box("trak"u8, [.. Box("tkhd"u8, [0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 0, .. Big(1), .. new byte[68]]), .. edits ?? [], .. media]);
        return [.. Box("ftyp"u8, [.. "isom"u8, 0, 0, 2, 0, .. "isom"u8]), .. Box("moov"u8, [.. Box("mvhd"u8, [.. scale, .. new byte[76]]), .. track,
            .. extends ? Box("mvex"u8, Box("trex"u8, [0, 0, 0, 0, .. Big(1), .. Big(1), .. new byte[12]])) : []])];
    }

    /// <summary>A FLAC of blocks of 65,535 equal samples with these numbers.</summary>
    private static byte[] Flac(int rate, int channels, IEnumerable<int> numbers)
    {
        var info = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(info, 65_535);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(2), 65_535);
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (ulong)rate << 44 | (ulong)(channels - 1) << 41 | 7UL << 36);
        using var file = new MemoryStream();
        file.Write([.. "fLaC"u8, 0x80, 0, 0, 34, .. info]);
        foreach (var number in numbers)
        {
            byte[] digits = number < 0x80 ? [(byte)number] : number < 0x800 ? [(byte)(0xC0 | number >> 6), (byte)(0x80 | number & 63)]
                : [(byte)(0xE0 | number >> 12), (byte)(0x80 | number >> 6 & 63), (byte)(0x80 | number & 63)];
            byte[] block = [0xFF, 0xF8, 0x70, (byte)(channels - 1 << 4), .. digits, 0xFF, 0xFE];
            block = [.. block, (byte)Sum(block, 8, 0x07), .. new byte[2 * channels]];
            var sum = Sum(block, 16, 0x8005);
            file.Write([.. block, (byte)(sum >> 8), (byte)sum]);
        }
        return file.ToArray();
    }

    private static int Sum(byte[] data, int width, int polynomial)
    {
        var sum = 0;
        foreach (var value in data)
        {
            sum ^= value << width - 8;
            for (var bit = 0; bit < 8; bit++) sum = (sum & 1 << width - 1) != 0 ? sum << 1 ^ polynomial : sum << 1;
            sum &= (1 << width) - 1;
        }
        return sum;
    }

    private static byte[] Big(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Box(ReadOnlySpan<byte> name, ReadOnlySpan<byte> body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        name.CopyTo(box.AsSpan(4));
        body.CopyTo(box.AsSpan(8));
        return box;
    }
}
