using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Xunit;

namespace Takt.Tests;

/// <summary>What speech models and voice assistants need: no silence at the ends, bare samples and live sound.</summary>
public sealed class VoiceTests
{
    private const int Rate = 16_000;

    /// <summary>A WAV with a tone between two stretches of room noise, all at the given levels in decibels.</summary>
    private static byte[] Message(double before, double speech, double after, double loud, double room, int channels = 1)
    {
        var random = new Random(5);
        var frames = (int)((before + speech + after) * Rate);
        var file = new byte[44 + frames * 2 * channels];
        Samples.WavHeader(file, Rate, channels);
        var (tone, noise) = (Math.Pow(10, loud / 20) * Math.Sqrt(2), Math.Pow(10, room / 20) * Math.Sqrt(3));
        for (var i = 0; i < frames; i++)
        {
            var speaks = i >= before * Rate && i < (before + speech) * Rate;
            var sample = (random.NextDouble() * 2 - 1) * noise + (speaks ? Math.Sin(i * 0.2) * tone : 0);
            for (var c = 0; c < channels; c++) BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + (i * channels + c) * 2), (short)(sample * 32767));
        }
        return file;
    }

    [Theory, InlineData(-15, -70), InlineData(-45, -80), InlineData(-20, -50), InlineData(-12, -120)]
    public void Silence_at_both_ends_is_cut_at_any_level(double loud, double room)
    {
        var done = RecordingTests.Done(Message(1.5, 4, 2, loud, room), new() { TrimSilence = true });
        Assert.Equal(1.25, done.Start.TotalSeconds, 0.021);
        Assert.Equal(4.5, done.Duration.TotalSeconds, 0.041);
        Assert.Equal(44 + (int)Math.Round(done.Duration.TotalSeconds * Rate) * 2, done.Bytes.Length);
        Assert.Equal(loud, done.LoudestDb, 0.3);
        Assert.Equal(7.5, done.Source.Duration.TotalSeconds, 0.001);
    }

    [Fact]
    public void What_remains_is_the_same_sound()
    {
        var file = Message(1, 3, 1, -20, -60, channels: 2);
        foreach (var output in (RecordingOutput[])[RecordingOutput.Wav, RecordingOutput.Flac])
        {
            var trimmed = RecordingTests.Done(file, new() { TrimSilence = true, Channels = 2, Output = output });
            var whole = Samples.Sound(RecordingTests.Done(file, new() { Channels = 2 }));
            var sound = Samples.Sound(output == RecordingOutput.Wav ? trimmed : RecordingTests.Done(trimmed.Bytes, new() { Channels = 2 }));
            Assert.Equal(whole.AsSpan((int)Math.Round(trimmed.Start.TotalSeconds * Rate) * 2, sound.Length).ToArray(), sound);
        }
    }

    [Fact]
    public void Without_clear_silence_nothing_is_cut()
    {
        Whole(Message(2, 3, 2, -20, -38)); // a loud room: better to keep the noise than to lose a word
        Whole(Message(3, 0, 0, 0, -65));   // nothing but the room
        Whole(Message(3, 0, 0, 0, -200));  // digital silence
        Whole(Message(0, 5, 0, -20, -70)); // nothing but speech
        Whole(Message(0, 0.05, 0, -20, -70));

        static void Whole(byte[] file)
        {
            var done = RecordingTests.Done(file, new() { TrimSilence = true });
            Assert.Equal(TimeSpan.Zero, done.Start);
            Assert.Equal(RecordingTests.Done(file).Bytes, done.Bytes);
        }
    }

    [Fact]
    public void A_click_is_not_speech()
    {
        var file = Message(2, 3, 1, -20, -65);
        for (var i = 0; i < 160; i++) BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + (Rate / 2 + i) * 2), (short)(i % 2 == 0 ? 20_000 : -20_000));
        Assert.Equal(1.75, RecordingTests.Done(file, new() { TrimSilence = true }).Start.TotalSeconds, 0.021);
    }

    [Fact]
    public void A_click_does_not_make_quiet_speech_look_like_silence()
    {
        // Silence, a loud click after half a second, a quiet word and then a louder one, 30 dB apart.
        var file = Message(3.5, 0, 0, 0, -200);
        for (var i = 0; i < 160; i++) Put(Rate / 2 + i, i % 2 == 0 ? 30_000 : -30_000);
        for (var i = 0; i < Rate / 2; i++) Put(Rate + i, (int)(64 * Math.Sin(i * 0.2)));
        for (var i = 0; i < Rate; i++) Put(2 * Rate + i, (int)(2048 * Math.Sin(i * 0.2)));
        for (var i = 0; i < 480; i++) Put(5 * Rate / 2 + 80 + i, i % 2 == 0 ? 30_000 : -30_000); // and a click of 30 ms, which lies in four steps of 10
        Assert.Equal(0.75, RecordingTests.Done(file, new() { TrimSilence = true }).Start.TotalSeconds, 0.021);

        void Put(int at, int value) => BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + at * 2), (short)value);
    }

    [Theory, InlineData(0.2), InlineData(0.35)]
    public void A_short_answer_is_cut_out_as_well(double speech)
    {
        var done = RecordingTests.Done(Message(2, speech, 2, -12, -65), new() { TrimSilence = true });
        Assert.Equal((1.75, speech + 0.5), (done.Start.TotalSeconds, done.Duration.TotalSeconds), (a, b) => Math.Abs(a.Item1 - b.Item1) < 0.021 && Math.Abs(a.Item2 - b.Item2) < 0.041);
    }

    [Fact]
    public void A_whistle_that_the_result_cannot_hold_does_not_count()
    {
        // A quiet tone of 1 kHz and then a loud one of 12 kHz, which is gone at 16 kHz.
        var file = new byte[44 + 4 * 48_000 * 2];
        Samples.WavHeader(file, 48_000);
        for (var i = 0; i < 48_000; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + (48_000 + i) * 2), (short)(80 * Math.Sin(i * Math.Tau / 48)));
            BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + (3 * 48_000 + i) * 2), (short)(32_000 * Math.Sin(i * Math.Tau / 4 + 0.7)));
        }
        Assert.Equal(0.75, RecordingTests.Done(file, new() { TrimSilence = true }).Start.TotalSeconds, 0.021);
    }

    [Fact]
    public void A_word_at_the_very_end_is_heard()
    {
        // 80 ms of sound, less than the tenth of a second in which the level is measured.
        Assert.InRange(RecordingTests.Done(Message(8.295, 0.08, 0, -12, -200)).LoudestDb, -14, -12);
        var split = Assert.IsType<RecordingResult.Split>(Recording.Split(Message(8.295, 0.08, 0, -12, -200), TimeSpan.FromSeconds(6)));
        Assert.InRange(split.Parts[^1].LoudestDb, -14, -12);
        Assert.Equal(-120, split.Parts[0].LoudestDb);
        // At this rate a hundredth of a second is no whole number of samples, and the last hundred would fall off the end.
        var file = new byte[44 + 44_100 * 2];
        Samples.WavHeader(file, 22_050);
        for (var i = 44_000; i < 44_100; i++) BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(44 + i * 2), (short)(i % 2 == 0 ? 16_384 : -16_384));
        Assert.InRange(RecordingTests.Done(file, new() { SampleRate = null }).LoudestDb, -20.5, -19);
    }

    [Fact]
    public void The_result_says_its_rate()
    {
        var file = Message(0, 1, 0, -20, -60);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24), 384_000);
        Assert.Equal(192_000, RecordingTests.Done(file, new() { Output = RecordingOutput.Pcm, SampleRate = null }).SampleRate);
        Assert.Equal(16_000, RecordingTests.Done(file).SampleRate);
        Assert.Equal(48_000, RecordingTests.Done(file, new() { Output = RecordingOutput.Opus }).SampleRate);
    }

    [Fact]
    public void Parts_know_where_they_were_before_trimming()
    {
        var split = Assert.IsType<RecordingResult.Split>(Recording.Split(Message(3, 14, 3, -20, -70), TimeSpan.FromSeconds(10), new() { TrimSilence = true }));
        Assert.Equal(2, split.Parts.Count);
        Assert.Equal(2.75, split.Parts[0].Start.TotalSeconds, 0.021);
        Assert.Equal((split.Parts[0].Start + split.Parts[0].Duration).TotalSeconds, split.Parts[1].Start.TotalSeconds, 0.0001);
        Assert.Equal(14.5, split.Duration.TotalSeconds, 0.041);
    }

    [Fact]
    public void Bare_samples_are_the_wav_without_its_header()
    {
        var file = Samples.File("chrome.webm");
        var bare = RecordingTests.Done(file, new() { Output = RecordingOutput.Pcm, SampleRate = 24_000 });
        Assert.Equal(RecordingTests.Done(file, new() { SampleRate = 24_000 }).Bytes[44..], bare.Bytes);
        Assert.Equal((".pcm", "audio/pcm"), (bare.Extension, bare.ContentType));
        Assert.Equal(6 * 24_000 * 2, bare.Bytes.Length);
    }

    [Theory, InlineData(48_000, 16_000, 1), InlineData(48_000, 24_000, 2), InlineData(24_000, 48_000, 1), InlineData(44_100, 16_000, 1), InlineData(16_000, 16_000, 2), InlineData(8_000, 24_000, 1)]
    public void Live_sound_does_not_depend_on_how_it_was_cut(int from, int to, int channels)
    {
        var random = new Random(9);
        var pcm = new byte[from / 2 * 2 * channels];
        for (var i = 0; i < pcm.Length / 2; i++) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(12_000 * Math.Sin(i / channels * 2 * Math.PI * 440 / from)));
        var atOnce = Run([pcm]);
        List<byte[]> pieces = [];
        for (var at = 0; at < pcm.Length;) // also in the middle of a sample, and empty ones
        {
            var now = Math.Min(pcm.Length - at, random.Next(0, 3) == 0 ? random.Next(0, 6) : random.Next(1, 9_000));
            pieces.Add(pcm[at..(at + now)]);
            at += now;
        }
        Assert.Equal(atOnce, Run(pieces));
        Assert.Equal(to / 2 * 2 * channels, atOnce.Length, 2.0 * channels);

        byte[] Run(IEnumerable<byte[]> parts)
        {
            var resampler = new PcmResampler(from, to, channels);
            using var all = new MemoryStream();
            foreach (var part in parts) all.Write(resampler.Process(part));
            all.Write(resampler.Finish());
            return all.ToArray();
        }
    }

    [Fact]
    public void Live_sound_waits_forty_samples_of_the_lower_rate_and_allocates_nothing()
    {
        foreach (var (from, to) in ((int, int)[])[(48_000, 16_000), (48_000, 24_000), (24_000, 48_000), (16_000, 48_000), (48_000, 8_000), (8_000, 24_000)])
        {
            var resampler = new PcmResampler(from, to);
            var piece = new byte[from / 50 * 2]; // 20 ms
            var given = resampler.Process(piece).Length / 2;
            Assert.Equal(40.0 / Math.Min(from, to), 0.020 - given / (double)to, 1.1 / Math.Min(from, to));
            for (var i = 0; i < 5; i++) resampler.Process(piece);
            // On a busy machine the counter jumps now and then without us. What we allocate would be there every time.
            Assert.Contains(0, Enumerable.Range(0, 5).Select(_ =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 100; i++) resampler.Process(piece);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }));
        }
    }

    [Fact]
    public void Samples_of_a_browser_give_the_same_as_bytes()
    {
        var shorts = Enumerable.Range(0, 4_800).Select(i => (short)(Math.Sin(i * 0.05) * 16_000)).ToArray();
        var (bytes, floats) = (new PcmResampler(48_000, 16_000), new PcmResampler(48_000, 16_000));
        Assert.Equal(bytes.Process(MemoryMarshal.AsBytes(shorts.AsSpan())), floats.Process(shorts.Select(s => s / 32768f).ToArray()));
        Assert.Equal(-9.2, bytes.LevelDb, 0.2);
        Assert.Equal(bytes.LevelDb, floats.LevelDb);
        floats.Process([float.NaN, float.PositiveInfinity, -1e30f]);
        Assert.InRange(floats.LevelDb, -120, 0);
        bytes.Process(new byte[9_600]);
        Assert.Equal(-120, bytes.LevelDb);
    }

    [Fact]
    public void Live_sound_refuses_what_makes_no_sense()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmResampler(7_999, 16_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmResampler(48_000, 200_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmResampler(48_000, 16_000, 3));
        Assert.Throws<ArgumentException>(() => { new PcmResampler(48_000, 16_000, 2).Process(new float[3]); });
        var halved = new PcmResampler(16_000, 16_000);
        halved.Process(new byte[3]);
        Assert.Throws<InvalidOperationException>(() => { halved.Process(new float[1]); });
        Assert.Equal(2, halved.Process(new byte[1]).Length);
        var finished = new PcmResampler(48_000, 16_000);
        finished.Finish();
        Assert.Throws<InvalidOperationException>(() => { finished.Process(new byte[2]); });
        Assert.Throws<InvalidOperationException>(() => { finished.Finish(); });
    }
}
