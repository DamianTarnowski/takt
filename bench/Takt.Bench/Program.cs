using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Takt;

// Usage: Takt.Bench <folder> [--native]. For every file: length measured without decoding, length after decoding, time, memory and distance
// from FFmpeg. With --native the rate of the source is kept, so the distance shows the decoders alone and not two different resamplers.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var native = args.Contains("--native");
var files = Directory.GetFiles(args[0]).Order().ToArray();
Console.WriteLine("file | found | measured s | Takt s | FFmpeg s | complete | loudest dB | measure ms | Takt ms | FFmpeg ms | Takt MB | dB from FFmpeg");
foreach (var path in files)
{
    var data = File.ReadAllBytes(path);
    var known = RecordingInfo.TryRead(data, out var info);
    var measure = Best(() => RecordingInfo.TryRead(data, out _), out _);
    RecordingResult? result = null;
    var before = GC.GetTotalAllocatedBytes(true);
    var process = Best(() => result = Recording.Process(data, new() { SampleRate = native ? null : 16_000 }, new() { MaxDuration = TimeSpan.FromHours(2) }), out var runs);
    var memory = (GC.GetTotalAllocatedBytes(true) - before) / runs / 1e6;
    var name = Path.GetFileName(path);
    if (result is not RecordingResult.Done done)
    {
        var no = (RecordingResult.Rejected)result!;
        Console.WriteLine($"{name} | {no.Reason}: {no.Message} ({process:F1} ms)");
        continue;
    }
    // The Opus decoder of FFmpeg itself differs from the reference one, so libopus does it.
    var watch = Stopwatch.GetTimestamp();
    var rate = BitConverter.ToInt32(done.Bytes, 24); // HE-AAC may decode to twice the rate the file states
    var theirs = FFmpeg(path, info.Codec == RecordingCodec.Opus, native ? null : 16_000);
    var time = Stopwatch.GetElapsedTime(watch).TotalMilliseconds;
    var ours = MemoryMarshal.Cast<byte, short>(done.Bytes.AsSpan(44));
    Console.WriteLine($"{name} | {info.Format} {info.Codec} {info.SampleRate}x{info.Channels} | {info.Duration.TotalSeconds:F3} | {done.Duration.TotalSeconds:F3} | {theirs.Length / (double)rate:F3} | {done.Complete} | {done.LoudestDb} | {measure:F2} | {process:F0} | {time:F0} | {memory:F1} | {(known ? Closest(ours, theirs, rate) : 0):F1}");
}

static double Best(Action work, out int runs)
{
    var best = double.MaxValue;
    var began = Stopwatch.GetTimestamp();
    for (runs = 0; runs < 3 && Stopwatch.GetElapsedTime(began).TotalSeconds < 2; runs++)
    {
        var start = Stopwatch.GetTimestamp();
        work();
        best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
    return best;
}

static short[] FFmpeg(string path, bool opus, int? rate)
{
    var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
    string[] list = ["-hide_banner", "-loglevel", "quiet", .. opus ? (string[])["-c:a", "libopus"] : [], "-i", path, "-map", "0:a:0", .. rate is { } wanted ? (string[])["-ar", $"{wanted}"] : [], "-ac", "1", "-f", "s16le", "-"];
    foreach (var item in list) start.ArgumentList.Add(item);
    using var run = Process.Start(start)!;
    var errors = run.StandardError.ReadToEndAsync();
    using var all = new MemoryStream();
    run.StandardOutput.BaseStream.CopyTo(all);
    run.WaitForExit();
    return MemoryMarshal.Cast<byte, short>(all.GetBuffer().AsSpan(0, (int)all.Length)).ToArray();
}

// Over up to four seconds from the middle, at the shift that fits best: programs differ in how much of the start they trim.
static double Closest(ReadOnlySpan<short> ours, ReadOnlySpan<short> theirs, int rate)
{
    var most = rate * 3 / 40;
    var length = Math.Min(rate * 4, Math.Min(ours.Length, theirs.Length) - 2 * most);
    if (length < 1000) return double.NaN;
    var from = Math.Max(most, (Math.Min(ours.Length, theirs.Length) - length) / 2);
    var best = double.MinValue;
    for (var shift = -most; shift <= most; shift++)
    {
        double signal = 0, error = 0;
        for (var i = from; i < from + length && i < theirs.Length && i + shift < ours.Length; i += 3)
        {
            signal += theirs[i] * (double)theirs[i];
            error += (theirs[i] - ours[i + shift]) * (double)(theirs[i] - ours[i + shift]);
        }
        best = Math.Max(best, 10 * Math.Log10((signal + 1e-9) / (error + 1e-9)));
    }
    return best;
}
