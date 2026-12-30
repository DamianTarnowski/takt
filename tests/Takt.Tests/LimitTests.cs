using System.Buffers.Binary;
using System.Diagnostics;
using Xunit;

namespace Takt.Tests;

/// <summary>What a hostile file may cost.</summary>
public sealed class LimitTests
{
    // One 60 ms packet of silence takes three bytes, so an hour takes about 600 KB.
    private static readonly byte[] SilentPacket = [0x18, 0xFF, 0xFE];

    [Fact]
    public void Ten_hours_of_silence_are_turned_away_before_decoding()
    {
        var file = Samples.WebM(SilentPacket, 600_000);
        Assert.True(RecordingInfo.TryRead(file, out var info));
        Assert.Equal(10, info.Duration.TotalHours, 0.001);
        Cheap(file, RecordingRejection.TooLong);
        Cheap(Samples.SilentFlac(5_000), RecordingRejection.TooLong); // 80 KB, 11 hours
    }

    [Fact]
    public void An_mp4_index_that_claims_billions_of_packets_costs_nothing()
    {
        var file = Samples.File("tone.m4a");
        var sizes = file.AsSpan().IndexOf("stsz"u8) + 4;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(sizes + 4), 1);             // every packet one byte long
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(sizes + 8), uint.MaxValue);
        var groups = file.AsSpan().IndexOf("stsc"u8) + 4;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(groups + 12), uint.MaxValue);
        Cheap(file, RecordingRejection.UnsupportedCodec); // the edit list does not fit so many packets
    }

    [Fact]
    public void The_limit_of_length_is_exact()
    {
        var file = Samples.File("chrome.webm");
        Assert.IsType<RecordingResult.Done>(Recording.Process(file, limits: new() { MaxDuration = TimeSpan.FromSeconds(6) }));
        Assert.Equal(RecordingRejection.TooLong, RecordingTests.Rejected(file, new() { MaxDuration = TimeSpan.FromSeconds(5.99) }));
    }

    [Fact]
    public async Task No_more_than_the_limit_is_taken_from_a_stream()
    {
        var file = Samples.File("tone.flac");
        using var stream = new Samples.Trickle(file) { Most = int.MaxValue };
        Assert.Equal(RecordingRejection.TooManyBytes, Assert.IsType<RecordingResult.Rejected>(await Recording.ProcessAsync(stream, limits: new() { MaxBytes = 1024 })).Reason);
        Assert.InRange(stream.Given, 1, 1025);
        using var exact = new Samples.Trickle(file) { Most = int.MaxValue };
        Assert.IsType<RecordingResult.Done>(await Recording.ProcessAsync(exact, limits: new() { MaxBytes = file.Length }));
    }

    [Fact]
    public async Task A_file_that_is_no_recording_is_not_read_to_the_end()
    {
        using var stream = new Samples.Trickle(new byte[5_000_000]);
        Assert.Equal(RecordingRejection.UnknownFormat, Assert.IsType<RecordingResult.Rejected>(await Recording.ProcessAsync(stream)).Reason);
        Assert.InRange(stream.Given, 1, 10_000); // a piece of an MP3 may begin in the middle of a frame, so 8 KB are needed
    }

    [Theory, InlineData(RecordingOutput.Wav), InlineData(RecordingOutput.Flac), InlineData(RecordingOutput.Opus)]
    public void Samples_that_are_no_numbers_do_no_harm(RecordingOutput output)
    {
        byte[] file = [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVEfmt "u8, 16, 0, 0, 0, 3, 0, 1, 0, 0x80, 0xBB, 0, 0, 0, 0xEE, 2, 0, 4, 0, 32, 0, .. "data"u8, 0xFF, 0xFF, 0xFF, 0xFF, .. new byte[400_000]];
        float[] odd = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.MaxValue, float.Epsilon];
        for (var i = 0; i < 1000; i++) BinaryPrimitives.WriteSingleLittleEndian(file.AsSpan(44 + i * 40), odd[i % 5]);
        var done = RecordingTests.Done(file, new() { Output = output });
        Assert.Equal(100_000 / 48_000.0, done.Duration.TotalSeconds, 0.001);
        Assert.InRange(done.LoudestDb, -120, 0);
    }

    [Fact]
    public void Work_can_be_cancelled()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => Recording.Process(Samples.File("tone.wav"), ct: stop.Token));
    }

    /// <summary>
    /// Damaged files must end in a result, soon, and never through a mistake inside a decoder. TAKT_FUZZ is the number of seconds.
    /// </summary>
    [Fact]
    public void Broken_files_never_throw()
    {
        var seconds = double.TryParse(Environment.GetEnvironmentVariable("TAKT_FUZZ"), out var given) ? given : 4;
        var seed = given > 0 ? Environment.TickCount : 1;
        var files = Samples.Tones.Concat(Samples.Browsers).Select(name => (name, file: Samples.File(name))).ToArray();
        var limits = new RecordingLimits { MaxDuration = TimeSpan.FromSeconds(20) };
        var clock = Stopwatch.StartNew();
        long tried = 0;
        var problems = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        Parallel.For(0, Math.Min(4, Environment.ProcessorCount), worker =>
        {
            var random = new Random(seed + worker);
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                var (name, file) = files[random.Next(files.Length)];
                var broken = Damage(file, random);
                var start = Stopwatch.GetTimestamp();
                string? problem = null;
                try
                {
                    var result = random.Next(4) == 0 ? Recording.Split(broken, TimeSpan.FromSeconds(5), limits: limits) : Recording.Process(broken, limits: limits);
                    if (result is RecordingResult.Rejected no && no.Message.Contains("made the decoder fail")) problem = no.Message;
                    if (result is RecordingResult.Split split && split.Parts.Any(p => p.Duration.TotalSeconds > 5)) problem = "a part too long";
                }
                catch (Exception e)
                {
                    problem = e.ToString().Split('\n') is var lines ? string.Join(' ', lines.Take(3)) : null;
                }
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 5) problem ??= "slow";
                if (problem is not null && problems.AddOrUpdate($"{name}: {problem}", 1, (_, count) => count + 1) == 1 && Environment.GetEnvironmentVariable("TAKT_KEEP") is { } folder)
                    File.WriteAllBytes(Path.Combine(folder, $"{problems.Count}-{name}"), broken);
                Interlocked.Increment(ref tried);
            }
        });
        TestContext.Current.TestOutputHelper?.WriteLine($"{tried} files, seed {seed}");
        Assert.True(problems.IsEmpty, string.Join('\n', problems.Select(p => $"{p.Value}x {p.Key}")));
        Assert.True(tried > 20);
    }

    /// <summary>The same without decoding, which tries our own readers hundreds of times faster.</summary>
    [Fact]
    public void Broken_files_never_throw_while_measured()
    {
        var seconds = double.TryParse(Environment.GetEnvironmentVariable("TAKT_FUZZ"), out var given) ? given : 2;
        var seed = given > 0 ? Environment.TickCount : 1;
        var files = Samples.Tones.Concat(Samples.Browsers).Select(Samples.File).ToArray();
        var clock = Stopwatch.StartNew();
        long tried = 0;
        Parallel.For(0, Math.Min(4, Environment.ProcessorCount), worker =>
        {
            var random = new Random(seed + worker);
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                RecordingInfo.TryRead(Damage(files[random.Next(files.Length)], random), out _);
                Interlocked.Increment(ref tried);
            }
        });
        TestContext.Current.TestOutputHelper?.WriteLine($"{tried} files, seed {seed}");
        Assert.True(tried > 100);
    }

    private static byte[] Damage(byte[] file, Random random)
    {
        var broken = (byte[])file.Clone();
        for (var rounds = random.Next(1, 4); rounds > 0; rounds--)
        {
            switch (random.Next(6))
            {
                case 0: broken = broken[..random.Next(1, broken.Length + 1)]; break;
                case 1: for (var i = random.Next(1, 40); i > 0; i--) broken[random.Next(broken.Length)] = (byte)random.Next(256); break;
                case 2: for (var i = random.Next(1, 10); i > 0; i--) broken[random.Next(Math.Min(1500, broken.Length))] ^= (byte)(1 << random.Next(8)); break;
                case 3:
                    var at = random.Next(broken.Length);
                    broken.AsSpan(at, Math.Min(random.Next(1, 9), broken.Length - at)).Fill(random.Next(2) == 0 ? (byte)0xFF : (byte)0);
                    break;
                case 4:
                    var from = random.Next(broken.Length);
                    broken = [.. broken.AsSpan(0, from), .. broken.AsSpan(random.Next(broken.Length))];
                    if (broken.Length == 0) broken = [0];
                    break;
                default:
                    // The index of an MP4 may be at the end.
                    for (var i = random.Next(1, 10); i > 0; i--) broken[broken.Length - 1 - random.Next(Math.Min(1500, broken.Length))] = (byte)random.Next(256);
                    break;
            }
        }
        return broken;
    }

    private static void Cheap(byte[] file, params RecordingRejection[] expected)
    {
        Recording.Process(Samples.File("tone.wav")); // compiled once already
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Quickly(500, () => Assert.IsType<RecordingResult.Rejected>(Recording.Process(file)));
        Assert.Contains(result.Reason, expected);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8_000_000);
    }

    /// <summary>A busy machine can stop any single try, so the best of three counts. A file that is really costly is slow every time.</summary>
    internal static T Quickly<T>(int milliseconds, Func<T> work)
    {
        for (var left = 2; ; left--)
        {
            var clock = Stopwatch.GetTimestamp();
            var result = work();
            var took = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            if (took <= milliseconds) return result;
            Assert.True(left > 0, $"{took:F0} ms instead of {milliseconds}");
        }
    }
}
