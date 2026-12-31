using System.Buffers.Binary;
using Xunit;

namespace Takt.Tests;

public sealed class RecordingTests
{
    public static TheoryData<string> Tones => [.. Samples.Tones];
    public static TheoryData<string> Browsers => [.. Samples.Browsers];
    public static TheoryData<string> All => [.. Samples.Tones, .. Samples.Browsers];

    [Theory]
    [InlineData("chrome.webm", RecordingFormat.WebM, 6.000, 2)]
    [InlineData("chrome.mp4", RecordingFormat.Mp4, 5.920, 2)]
    [InlineData("firefox.webm", RecordingFormat.WebM, 5.013, 1)]
    [InlineData("firefox.ogg", RecordingFormat.Ogg, 5.004, 1)]
    public void Browser_recordings_are_measured_without_decoding(string name, RecordingFormat format, double seconds, int channels)
    {
        Assert.True(RecordingInfo.TryRead(Samples.File(name), out var info));
        Assert.Equal((format, RecordingCodec.Opus, 48_000, channels, true), (info.Format, info.Codec, info.SampleRate, info.Channels, info.Complete));
        Assert.Equal(seconds, info.Duration.TotalSeconds, 0.001);
    }

    [Theory, MemberData(nameof(All))]
    public void The_measured_length_is_the_decoded_length(string name)
    {
        var done = Done(Samples.File(name));
        Assert.True(done.Complete);
        Assert.Equal(done.Source.Duration.TotalSeconds, done.Duration.TotalSeconds, 0.001);
    }

    [Theory, MemberData(nameof(All))]
    public void The_result_is_a_16_kHz_mono_wav(string name)
    {
        var done = Done(Samples.File(name));
        var file = done.Bytes.AsSpan();
        Assert.True(file.StartsWith("RIFF"u8) && file[8..16].SequenceEqual("WAVEfmt "u8) && file[36..40].SequenceEqual("data"u8));
        Assert.Equal(file.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(file[4..]));
        Assert.Equal(file.Length - 44, BinaryPrimitives.ReadInt32LittleEndian(file[40..]));
        Assert.Equal((1, 16_000, 16), (BinaryPrimitives.ReadInt16LittleEndian(file[22..]), BinaryPrimitives.ReadInt32LittleEndian(file[24..]), BinaryPrimitives.ReadInt16LittleEndian(file[34..])));
        Assert.Equal((file.Length - 44) / 32_000.0, done.Duration.TotalSeconds, 0.0001);
        Assert.InRange(done.LoudestDb, -40, -3);
        Assert.Equal(("audio/wav", ".wav"), (done.ContentType, done.Extension));
    }

    [Theory, MemberData(nameof(Tones))]
    public void Every_format_gives_the_same_sound(string name)
    {
        var expected = Samples.Sound(Done(Samples.File("tone.flac")));
        var actual = Samples.Sound(Done(Samples.File(name)));
        Assert.InRange(actual.Length, 48_000 - 800, 48_000 + 1200);
        double best = 0;
        for (var shift = -800; shift <= 800; shift++)
        {
            double signal = 0, error = 0;
            for (var i = 4_000; i < 40_000; i += 3)
            {
                signal += expected[i] * (double)expected[i];
                error += Math.Pow(expected[i] - actual[i + shift], 2);
            }
            best = Math.Max(best, 10 * Math.Log10(signal / (error + 1)));
        }
        Assert.True(best > 12, $"{best:F1} dB");
    }

    [Theory, InlineData(RecordingOutput.Flac, "audio/flac", 16_000), InlineData(RecordingOutput.Opus, "audio/ogg", 48_000)]
    public void Other_outputs_can_be_read_back(RecordingOutput output, string type, int rate)
    {
        var done = Done(Samples.File("chrome.webm"), new() { Output = output });
        Assert.Equal(type, done.ContentType);
        Assert.True(RecordingInfo.TryRead(done.Bytes, out var info));
        Assert.Equal((rate, 1, true), (info.SampleRate, info.Channels, info.Complete));
        Assert.Equal(6, info.Duration.TotalSeconds, 0.001);
        if (output == RecordingOutput.Flac) Assert.Equal(Done(Samples.File("chrome.webm")).Bytes, Done(done.Bytes).Bytes);
    }

    [Fact]
    public void Rate_and_channels_can_be_kept()
    {
        var done = Done(Samples.File("chrome.webm"), new() { SampleRate = null, Channels = 2 });
        Assert.Equal(44 + 6 * 48_000 * 4, done.Bytes.Length);
    }

    [Theory]
    [InlineData("tone.wav"), InlineData("tone.flac"), InlineData("tone.mp3"), InlineData("tone-opus.ogg"), InlineData("tone-vorbis.ogg")]
    [InlineData("tone-fragments.mp4"), InlineData("chrome.webm"), InlineData("chrome.mp4"), InlineData("firefox.ogg"), InlineData("firefox.webm")]
    public void A_recording_cut_short_is_kept_and_marked(string name)
    {
        var file = Samples.File(name);
        var whole = Done(file).Duration;
        var cut = file[..(file.Length * 7 / 10 + 1)];
        var part = Done(cut);
        Assert.False(part.Complete);
        Assert.InRange(part.Duration / whole, 0.3, 0.9);
        Assert.Equal(RecordingRejection.Incomplete, Rejected(cut, new() { AcceptIncomplete = false }));
        Assert.IsType<RecordingResult.Done>(Recording.Process(file, limits: new() { AcceptIncomplete = false }));
    }

    /// <summary>Apple's encoder says only in a comment for iTunes how much silence it added at both ends.</summary>
    [Theory, InlineData("tone-apple.m4a"), InlineData("tone-apple-he.m4a")]
    public void Silence_added_by_the_encoder_of_Apple_is_not_counted(string name)
    {
        var expected = Done(Samples.File("tone.flac"), new() { SampleRate = 48_000 });
        Assert.True(RecordingInfo.TryRead(Samples.File(name), out var info));
        Assert.Equal(expected.Duration.TotalSeconds, info.Duration.TotalSeconds, 0.0001);
        var file = Samples.File(name);
        "xxxx"u8.CopyTo(file.AsSpan(file.AsSpan().IndexOf("iTunSMPB"u8)));
        Assert.True(RecordingInfo.TryRead(file, out info));
        Assert.InRange(info.Duration - expected.Duration, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public void A_codec_that_is_not_supported_is_named()
    {
        Assert.Equal(RecordingRejection.UnsupportedCodec, Rejected(Samples.File("tone-alac-cut.m4a")));
        var file = Samples.File("chrome.webm");
        "A_ABCD"u8.CopyTo(file.AsSpan(file.AsSpan().IndexOf("A_OPUS"u8)));
        var no = Assert.IsType<RecordingResult.Rejected>(Recording.Process(file));
        Assert.Equal(RecordingRejection.UnsupportedCodec, no.Reason);
        Assert.Contains("A_ABCD", no.Message);
    }

    [Fact]
    public void An_mp4_without_its_index_is_damaged() => Assert.Equal(RecordingRejection.Damaged, Rejected(Samples.File("tone.m4a")[..20_000]));

    [Fact]
    public void Silence_is_told_by_its_level()
    {
        var wav = Samples.File("tone.wav");
        wav.AsSpan(wav.AsSpan().IndexOf("data"u8) + 8).Clear();
        Assert.Equal(-120, Done(wav).LoudestDb);
    }

    [Fact]
    public void Other_files_are_unknown()
    {
        Assert.Equal(RecordingRejection.Empty, Rejected([]));
        Assert.Equal(RecordingRejection.UnknownFormat, Rejected("Not a recording, only a text that somebody named voice.mp3."u8.ToArray()));
        Assert.Equal(RecordingRejection.UnknownFormat, Rejected([0x89, 0x50, 0x4E, 0x47, .. new byte[100]]));
        Assert.Equal(RecordingRejection.FormatNotAllowed, Rejected(Samples.File("tone.mp3"), new() { Formats = new HashSet<RecordingFormat> { RecordingFormat.Wav } }));
    }

    [Fact]
    public void A_senseless_request_throws()
    {
        var file = Samples.File("tone.wav");
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Process(file, new() { SampleRate = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Process(file, new() { Channels = 3 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Process(file, new() { Output = (RecordingOutput)9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Process(file, limits: new() { MaxDuration = TimeSpan.Zero }));
    }

    [Fact]
    public void What_an_output_ignores_may_be_anything()
    {
        var file = Samples.File("tone.wav");
        Assert.Equal(Done(file).Bytes, Done(file, new() { Bitrate = 0 }).Bytes);
        Assert.Equal(48_000, Done(file, new() { Output = RecordingOutput.Opus, SampleRate = 1 }).SampleRate);
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Process(file, new() { Output = RecordingOutput.Opus, Bitrate = 0 }));
    }

    internal static RecordingResult.Done Done(byte[] file, RecordingRequest? request = null)
    {
        var result = Recording.Process(file, request);
        return result as RecordingResult.Done ?? throw new Xunit.Sdk.XunitException(result.ToString());
    }

    internal static RecordingRejection Rejected(byte[] file, RecordingLimits? limits = null) => Assert.IsType<RecordingResult.Rejected>(Recording.Process(file, limits: limits)).Reason;
}
