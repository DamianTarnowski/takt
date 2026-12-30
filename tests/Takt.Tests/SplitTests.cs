using Xunit;

namespace Takt.Tests;

/// <summary>Long recordings cut at pauses.</summary>
public sealed class SplitTests
{
    private const int Rate = 8_000;

    /// <summary>
    /// Sentences of 5 to 9 seconds with half a second of quiet noise between them, and in the middle of each a gap too short for a cut.
    /// </summary>
    private static byte[] Speech(double seconds, List<(double From, double To)>? pauses = null)
    {
        var sound = new float[(int)(seconds * Rate)];
        var random = new Random(7);
        var at = 0.0;
        while (at < seconds)
        {
            var sentence = 5 + random.NextDouble() * 4;
            for (var i = (int)(at * Rate); i < Math.Min(sound.Length, (int)((at + sentence) * Rate)); i++)
                sound[i] = Math.Abs(i / (double)Rate - at - sentence / 2) < 0.1 ? 0 : 0.3f * MathF.Sin(i * 0.3f) + 0.01f * random.NextSingle();
            at += sentence;
            pauses?.Add((at, at + 0.5));
            for (var i = (int)(at * Rate); i < Math.Min(sound.Length, (int)((at + 0.5) * Rate)); i++) sound[i] = 0.002f * random.NextSingle();
            at += 0.5;
        }
        using var writer = new PartWriter(new(), Rate, seconds, null, int.MaxValue);
        writer.Write(sound);
        return Assert.Single(writer.Finish()).Bytes;
    }

    [Theory, InlineData(RecordingOutput.Wav, 30), InlineData(RecordingOutput.Wav, 61.5), InlineData(RecordingOutput.Flac, 45)]
    public void Parts_are_the_whole_recording_cut_in_its_pauses(RecordingOutput output, double longest)
    {
        List<(double From, double To)> pauses = [];
        var file = Speech(200, pauses);
        var split = Split(file, longest, new() { Output = output });
        Assert.True(split.Complete);
        Assert.Equal(200, split.Duration.TotalSeconds, 0.001);
        Assert.InRange(split.Parts.Count, (int)Math.Ceiling(200 / longest), (int)Math.Ceiling(200 / longest * 1.5));
        var end = TimeSpan.Zero;
        foreach (var part in split.Parts)
        {
            Assert.Equal(end.TotalSeconds, part.Start.TotalSeconds, 0.000001); // a sample is 125 microseconds
            Assert.InRange(part.Duration.TotalSeconds, longest / 4, longest);
            Assert.InRange(part.LoudestDb, -15, -10);
            if (part != split.Parts[0]) Assert.Contains(pauses, p => p.From + 0.1 < part.Start.TotalSeconds && part.Start.TotalSeconds < p.To - 0.1);
            end = part.Start + part.Duration;
        }
        var whole = Samples.Sound(RecordingTests.Done(file));
        Assert.Equal(whole, split.Parts.SelectMany(p => Samples.Sound(RecordingTests.Done(p.Bytes))));
    }

    [Fact]
    public void A_short_recording_is_one_part()
    {
        var file = Samples.File("chrome.webm");
        var split = Split(file, 6);
        Assert.Equal(RecordingTests.Done(file).Bytes, Assert.Single(split.Parts).Bytes);
        Assert.Equal((".wav", "audio/wav"), (split.Extension, split.ContentType));
    }

    /// <summary>No part may be longer than asked for, and a recording of exactly that length must stay whole, whatever binary fractions do to it.</summary>
    [Fact]
    public void A_recording_as_long_as_a_part_stays_whole()
    {
        foreach (var rate in (int[])[8_000, 16_000, 44_100, 48_000])
            for (var seconds = 5; seconds < 40; seconds++)
                foreach (var more in (int[])[0, 1])
                {
                    using var writer = new PartWriter(new(), rate, seconds + more / (double)rate, seconds, 1 << 20);
                    writer.Write(new float[seconds * rate + more]);
                    var parts = writer.Finish();
                    Assert.Equal(1 + more, parts.Count);
                    Assert.All(parts, p => Assert.InRange(p.Duration, TimeSpan.Zero, TimeSpan.FromSeconds(seconds)));
                }
    }

    /// <summary>In stereo and through a change of rate the parts are still the whole recording, sample by sample.</summary>
    [Fact]
    public void Nothing_is_lost_or_repeated_at_a_cut()
    {
        var file = Speech(47);
        var request = new RecordingRequest { SampleRate = 44_100, Channels = 2 };
        var split = Split(file, 11, request);
        Assert.Equal(Samples.Sound(RecordingTests.Done(file, request)), split.Parts.SelectMany(p => Samples.Sound(new(p.Bytes, default, default, true, 0, default))));
        Assert.Equal(44_100, split.SampleRate);
    }

    [Fact]
    public void All_parts_together_have_a_limit()
    {
        using var writer = new PartWriter(new(), Rate, 30, 5, 1 << 20);
        writer.Write(new float[30 * Rate]);
        Assert.InRange(writer.Length, 28 * Rate * 2, 30 * Rate * 2 + 500);
    }

    [Fact]
    public void Parts_in_opus_play_as_long_as_they_say()
    {
        var split = Split(Speech(70), 30, new() { Output = RecordingOutput.Opus });
        Assert.Equal(70, split.Parts.Sum(p => p.Duration.TotalSeconds), 0.001);
        foreach (var part in split.Parts)
        {
            Assert.True(RecordingInfo.TryRead(part.Bytes, out var info));
            Assert.Equal((part.Duration.TotalSeconds, true), (Math.Round(info.Duration.TotalSeconds, 4), info.Complete), (a, b) => Math.Abs(a.Item1 - b.Item1) < 0.001 && a.Item2 == b.Item2);
        }
    }

    /// <summary>The measured length only plans, so a wrong one must not make a part too long, empty or endless.</summary>
    [Theory, InlineData(0), InlineData(3), InlineData(55), InlineData(61), InlineData(100), InlineData(5000)]
    public void A_wrong_measurement_changes_only_the_plan(double expected)
    {
        var random = new Random(3);
        foreach (var longest in (double[])[5, 7.3, 20, 60])
        {
            using var writer = new PartWriter(new() { Channels = 2 }, Rate, expected, longest, 1 << 20);
            const int frames = 61 * Rate + 17;
            var block = new float[2 * 5_000];
            for (var left = frames; left > 0;)
            {
                var now = Math.Min(left, random.Next(1, 5_000));
                for (var i = 0; i < 2 * now; i++) block[i] = random.NextSingle() - 0.5f; // no pause anywhere
                writer.Write(block.AsSpan(0, 2 * now));
                left -= now;
            }
            var parts = writer.Finish();
            Assert.Equal(frames, parts.Sum(p => (p.Bytes.Length - 44) / 4));
            Assert.All(parts, p => Assert.InRange(p.Duration.TotalSeconds, 1.0 / Rate, longest));
            Assert.InRange(parts.Count, 1, (int)(61 / longest * 4) + 1);
        }
    }

    [Fact]
    public void The_same_files_are_turned_away()
    {
        Assert.Equal(RecordingRejection.TooLong, Assert.IsType<RecordingResult.Rejected>(Recording.Split(Speech(20), TimeSpan.FromSeconds(10), limits: new() { MaxDuration = TimeSpan.FromSeconds(19) })).Reason);
        Assert.Equal(RecordingRejection.Empty, Assert.IsType<RecordingResult.Rejected>(Recording.Split(default, TimeSpan.FromSeconds(10))).Reason);
        Assert.Throws<ArgumentOutOfRangeException>(() => Recording.Split(Speech(6), TimeSpan.FromSeconds(4.9)));
    }

    private static RecordingResult.Split Split(byte[] file, double longest, RecordingRequest? request = null)
    {
        var result = Recording.Split(file, TimeSpan.FromSeconds(longest), request);
        return result as RecordingResult.Split ?? throw new Xunit.Sdk.XunitException(result.ToString());
    }
}
